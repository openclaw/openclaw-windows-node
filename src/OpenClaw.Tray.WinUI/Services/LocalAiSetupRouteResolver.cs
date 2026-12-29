using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.SetupEngine;

namespace OpenClawTray.Services;

/// <summary>Shared route inspection for Settings and the already-open setup window.</summary>
internal sealed class LocalAiSetupRouteResolver(
    Func<GatewayRegistry?> getRegistry, string dataDir, string localDataDir, string defaultDistroName,
    Func<string, string?, ExistingConfigDetector.ExistingConfig>? detectExisting = null,
    Func<string, string, bool, CancellationToken, Task<int?>>? readManagedListenerPort = null,
    SetupConfig? activeSetup = null,
    string[]? setupArguments = null)
{
    public async Task<LocalAiSetupResolution> ResolveAsync(CancellationToken ct = default)
    {
        var registry = getRegistry();
        if (registry is null)
            return new(LocalAiSetupRoute.Blocked);
        var initial = registry.GetSnapshot();
        var owners = LocalAiGatewayDistroResolver.FindOwners(initial.Records);
        // Settings and onboarding share this route. A saved managed gateway is not
        // recovered while a different gateway is selected. Stop before distro inspection.
        if (owners.Count == 1 &&
            !string.Equals(registry.GetActive()?.Id, owners[0].Id, StringComparison.Ordinal))
            return new(LocalAiSetupRoute.Blocked);
        var distro = owners.Count == 1
            ? GatewayRecordEditing.ResolveManagedDistroName(owners[0])!.Trim() : defaultDistroName;
        var ownerId = owners.Count == 1 ? owners[0].Id : null;
        var existing = await Task.Run(() => detectExisting is null
            ? ExistingConfigDetector.Detect(dataDir, distro, localDataDir, ownerId)
            : detectExisting(distro, ownerId), ct).WaitAsync(ct);
        string? managedTailscaleAdministrationUrl = null;
        if (owners.Count == 1 &&
            GatewayRecordEditing.IsManagedTailscaleServeRecord(owners[0]))
        {
            // Run nothing inside the distro until it is proven app-owned for this gateway.
            if (!LocalAiRecoveryPolicy.OwnsExistingGateway(existing, ownerId!, distro))
                return new(LocalAiSetupRoute.Blocked);
            var user = activeSetup is not null
                ? activeSetup.Wsl?.User
                : await Task.Run(() => WslConfig.ResolveSetupUser(setupArguments ?? []), ct).WaitAsync(ct);
            if (user is null || !WslConfig.IsValidLinuxUserName(user) || !await StillSelectedAsync())
                return new(LocalAiSetupRoute.Blocked);
            var readPort = readManagedListenerPort ?? ManagedGatewayListenerPort.TryReadAsync;
            var proven = await readPort(distro, user, activeSetup is not null, ct).WaitAsync(ct);
            if (proven is not int port)
                return new(LocalAiSetupRoute.Blocked);
            managedTailscaleAdministrationUrl =
                GatewayRecordEditing.RecoveryAdministrationUrl(owners[0], port);
            if (!LocalAiSetupRoutePolicy.HasManagedTailscaleAdministration(
                    owners[0], managedTailscaleAdministrationUrl))
                return new(LocalAiSetupRoute.Blocked);
        }
        else if (owners.Count == 1 &&
            !GatewayRecordEditing.AreEquivalentLoopbackEndpoints(owners[0].Url, existing.LocalGatewayUrl))
            return new(LocalAiSetupRoute.Blocked);
        LocalAiResolvedInstall? install = null;
        try { install = await new LocalAiManifestStore(new(localDataDir)).LoadAsync(ct); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // A damaged Local AI receipt does not revoke ownership of the existing Gateway.
        }
        ct.ThrowIfCancellationRequested();
        // Connection can switch gateways while the distro, listener or receipt is being inspected.
        if (ownerId is not null && !await StillSelectedAsync())
            return new(LocalAiSetupRoute.Blocked);
        return LocalAiSetupRoutePolicy.Decide(owners, existing.HasLocalGateway, existing.LocalGatewayId,
            existing.HasDistro, existing.HasDistroDataDirectory, existing.DistroIsAppOwned,
            install?.Manifest.ModelCatalogId, install?.Manifest.RequestedPort,
            managedTailscaleAdministrationUrl);

        async Task<bool> StillSelectedAsync()
        {
            if (activeSetup is null && !GatewayRecordEditing.IsManagedTailscaleServeRecord(owners[0]))
                return getRegistry()?.GetActive()?.Id == ownerId;

            // The detector checks the distro, but another instance can switch the persisted selection.
            var saved = new GatewayRegistry(dataDir);
            await Task.Run(saved.Load, ct).WaitAsync(ct);
            return GatewayRegistry.HasSameSetupAuthority(initial, saved.GetSnapshot()) &&
                getRegistry() is { } current && GatewayRegistry.HasSameSetupAuthority(initial, current.GetSnapshot());
        }
    }
}
