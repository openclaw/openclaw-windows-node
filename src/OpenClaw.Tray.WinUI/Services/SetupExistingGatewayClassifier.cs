using OpenClaw.Shared;
using OpenClaw.Connection;
using System.Text.Json;

namespace OpenClawTray.Services;

public enum SetupExistingGatewayKind
{
    None = 0,
    AppOwnedLocalWsl = 1,
    ExternalOnly = 2,
}

public static class SetupExistingGatewayClassifier
{
    private static string AppOwnedDistroName => AppIdentity.SetupDistroName;

    /// <summary>
    /// Determines whether Settings has WSL installation evidence. A native loopback
    /// connection alone is not evidence, but must not hide a coexisting WSL install.
    /// </summary>
    public static bool HasWslInstallationForSettings(
        bool hasSetupState,
        IEnumerable<GatewayRecord>? records,
        GatewayRecord? activeGateway,
        string? legacyGatewayUrl) =>
        hasSetupState
        || WslKeepAlivePolicy.HasSetupManagedLocalGateway(records)
        || (activeGateway?.NativePackageFamilyName is null
            && legacyGatewayUrl is not null
            && LocalGatewayUrlClassifier.IsLocalGatewayUrl(legacyGatewayUrl));

    public static SetupExistingGatewayKind ClassifyWithoutWslProbe(
        GatewayRegistry? registry,
        SettingsManager settings,
        string dataPath)
    {
        return HasAnyExistingGatewayConnection(registry, settings, dataPath)
            ? SetupExistingGatewayKind.ExternalOnly
            : SetupExistingGatewayKind.None;
    }

    public static async Task<SetupExistingGatewayKind> ClassifyAsync(
        GatewayRegistry? registry,
        SettingsManager settings,
        string dataPath,
        IWslCommandRunner? wsl = null,
        CancellationToken cancellationToken = default,
        string? localDataPath = null)
    {
        var hasAnyGateway = HasAnyExistingGatewayConnection(registry, settings, dataPath);
        if (await HasAppOwnedLocalWslGatewayAsync(
                registry,
                localDataPath ?? ResolveLocalDataPath(),
                wsl,
                cancellationToken).ConfigureAwait(false))
        {
            return SetupExistingGatewayKind.AppOwnedLocalWsl;
        }

        return hasAnyGateway ? SetupExistingGatewayKind.ExternalOnly : SetupExistingGatewayKind.None;
    }

    public static bool HasAnyExistingGatewayConnection(
        GatewayRegistry? registry,
        SettingsManager settings,
        string dataPath)
    {
        if (registry is not null)
        {
            var activeGatewayId = registry.ActiveGatewayId;
            var activeRecord = registry.GetAll().FirstOrDefault(record =>
                string.Equals(record.Id, activeGatewayId, StringComparison.Ordinal));
            if (activeRecord is not null && HasUsableGatewayRecord(registry, activeRecord))
            {
                return true;
            }

            foreach (var record in registry.GetAll())
            {
                if (string.Equals(record.Id, activeGatewayId, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    if (HasUsableGatewayRecord(registry, record))
                    {
                        return true;
                    }
                }
                catch (DeviceIdentityLoadException)
                {
                    if (HasSavedGatewayToken(record))
                    {
                        Logger.Warn(
                            $"Saved gateway token kept for {record.Id} because its identity file could not be read.");
                        return true;
                    }

                    Logger.Debug($"Skipping unusable inactive gateway identity during setup inventory: {record.Id}");
                }
            }
        }

        return StartupSetupState.HasUsableOperatorConfiguration(settings, dataPath);
    }

    public static bool HasUsableGatewayRecord(GatewayRegistry registry, GatewayRecord record)
    {
        // The active identity is read before a saved token. A corrupt active file
        // must still throw so headless setup reports recovery instead of success.
        // An inactive record with a saved token is kept by the caller.
        var identityDir = registry.GetIdentityDirectory(record.Id);
        var hasOperatorDeviceToken = DeviceIdentity.HasStoredDeviceTokenForRole(
            identityDir,
            "operator",
            NullLogger.Instance);
        var hasNodeDeviceToken = !hasOperatorDeviceToken
            && DeviceIdentity.HasStoredDeviceTokenForRole(identityDir, "node", NullLogger.Instance);

        return HasSavedGatewayToken(record) || hasOperatorDeviceToken || hasNodeDeviceToken;
    }

    private static bool HasSavedGatewayToken(GatewayRecord record) =>
        !string.IsNullOrWhiteSpace(record.SharedGatewayToken)
        || !string.IsNullOrWhiteSpace(record.BootstrapToken);

    private static async Task<bool> HasAppOwnedLocalWslGatewayAsync(
        GatewayRegistry? registry,
        string localDataPath,
        IWslCommandRunner? wsl,
        CancellationToken cancellationToken)
    {
        var hasLocalSetupEvidence = HasLocalSetupEvidence(registry, localDataPath);
        wsl ??= new WslExeCommandRunner(NullLogger.Instance);
        try
        {
            var distros = await wsl.ListDistrosAsync(cancellationToken).ConfigureAwait(false);
            var hasAppOwnedDistro = distros.Any(d => string.Equals(d.Name, AppOwnedDistroName, StringComparison.OrdinalIgnoreCase));
            return hasAppOwnedDistro && hasLocalSetupEvidence;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[SetupExistingGatewayClassifier] WSL distro probe failed: {ex.Message}");
            return hasLocalSetupEvidence;
        }
    }

    private static bool HasLocalSetupEvidence(GatewayRegistry? registry, string localDataPath)
    {
        if (registry is not null
            && registry.GetAll().Any(record =>
                record.IsLocal
                && record.SshTunnel is null
                && (LocalGatewayUrlClassifier.IsLocalGatewayUrl(record.Url)
                    || !string.IsNullOrWhiteSpace(record.SetupManagedDistroName))))
        {
            return true;
        }

        var setupStatePath = Path.Combine(localDataPath, "setup-state.json");
        if (File.Exists(setupStatePath) && SetupStateLooksLocal(setupStatePath))
        {
            return true;
        }

        return false;
    }

    private static bool SetupStateLooksLocal(string setupStatePath)
    {
        try
        {
            var json = File.ReadAllText(setupStatePath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var distroMatches = root.TryGetProperty("DistroName", out var distroEl)
                && string.Equals(distroEl.GetString(), AppOwnedDistroName, StringComparison.OrdinalIgnoreCase);
            if (!distroMatches)
            {
                return false;
            }

            if (root.TryGetProperty("Phase", out var phaseEl))
            {
                return PhaseLooksActiveOrComplete(phaseEl);
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[SetupExistingGatewayClassifier] Failed to read setup-state.json: {ex.Message}");
            return false;
        }
    }

    public static string ResolveLocalDataPath()
    {
        if (Environment.GetEnvironmentVariable("OPENCLAW_TRAY_LOCALAPPDATA_DIR") is { Length: > 0 } localAppDataRoot)
            return Path.Combine(localAppDataRoot, AppIdentity.DataDirectoryName);

        if (Environment.GetEnvironmentVariable("OPENCLAW_TRAY_LOCAL_DATA_DIR") is { Length: > 0 } localDataDir)
            return localDataDir;

        return AppIdentity.ResolveSetupLocalDataDirectory();
    }

    private static bool PhaseLooksActiveOrComplete(JsonElement phaseEl)
    {
        if (phaseEl.ValueKind == JsonValueKind.Number && phaseEl.TryGetInt32(out var phaseNumber))
        {
            // LocalGatewaySetupPhase: 0=NotStarted; historical failed/cancelled
            // state is represented by Status, not by Phase. Any later phase is
            // enough evidence that this is an app-owned local setup.
            return phaseNumber > 0;
        }

        if (phaseEl.ValueKind == JsonValueKind.String)
        {
            var phaseName = phaseEl.GetString();
            return phaseName is not (null or "NotStarted" or "Failed" or "Cancelled");
        }

        return false;
    }
}
