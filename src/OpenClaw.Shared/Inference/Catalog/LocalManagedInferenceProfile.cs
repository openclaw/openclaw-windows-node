using System.Runtime.InteropServices;

namespace OpenClaw.Shared.Inference.Catalog;

/// <summary>A paired runtime/model recipe and its host resource requirements.</summary>
public sealed record LocalManagedInferenceProfile(
    LlamaRuntimeVariant Runtime,
    LocalModelInfo Model,
    LocalInferenceRunProfile RunProfile)
{
    public GpuVendor GpuVendor => GpuVendor.Nvidia;
    public long RequiredGpuMemoryBytes => LocalInferenceEligibility.GetRequiredMemoryBytes(Model, RunProfile);
    public long MinimumSystemMemoryBytes => Model.MinimumSystemMemoryBytes;
    public long MinimumFreeDiskBytes => Model.MinimumFreeDiskBytes;

    /// <summary>
    /// Room for the extracted runtime and its retained archives, excluding the weights copy.
    /// </summary>
    internal const long RuntimeDiskReserveBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Free space the runtime destination needs when the model cache is on another volume.
    /// </summary>
    public long MinimumRuntimeDiskBytes => RuntimeDiskBytes(sharesVolume: false);

    private long RuntimeDiskBytes(bool sharesVolume)
    {
        // On x64 the b13171 archives, extracted files and IQ3 weights copy occupy 12.27 GiB.
        // A shared volume can use the cache floor's spare room (23.45 GiB combined).
        if (!sharesVolume && Runtime.Architecture == Architecture.X64 &&
            Model.Id == LocalModelCatalog.Inkling2MiniIq3XxsModelId)
            return 13L * 1024 * 1024 * 1024;

        // Split models need a compatibility copy of only their first shard.
        return Model.WeightShards.IsDefaultOrEmpty
            ? MinimumFreeDiskBytes
            : Math.Min(MinimumFreeDiskBytes, checked(Model.Weights.SizeBytes + RuntimeDiskReserveBytes));
    }

    /// <summary>The destination that lacks room for this profile, or None when it fits or disk facts are unknown.</summary>
    public LocalAiDiskShortfall DiskShortfall(HostHardwareInfo hardware) =>
        hardware.LocalAiDiskSpace is { } disk
            ? disk.Shortfall(RuntimeDiskBytes(disk.SharesVolume), MinimumFreeDiskBytes)
            : LocalAiDiskShortfall.None;

    /// <summary>
    /// The free space to report. When only one of two separate volumes is short, this is
    /// that volume's own requirement, so the user is not asked to free the other's.
    /// </summary>
    public long RequiredDiskBytes(HostHardwareInfo hardware) => DiskShortfall(hardware) switch
    {
        LocalAiDiskShortfall.RuntimeVolume => MinimumRuntimeDiskBytes,
        LocalAiDiskShortfall.ModelCacheVolume => MinimumFreeDiskBytes,
        _ => hardware.LocalAiDiskSpace is { } disk
            ? disk.RequiredBytes(RuntimeDiskBytes(disk.SharesVolume), MinimumFreeDiskBytes)
            : MinimumFreeDiskBytes,
    };

    /// <summary>Free space on the destination <see cref="RequiredDiskBytes"/> describes.</summary>
    public long? AvailableDiskBytes(HostHardwareInfo hardware) => DiskShortfall(hardware) switch
    {
        LocalAiDiskShortfall.RuntimeVolume => hardware.LocalAiDiskSpace!.RuntimeAvailableBytes,
        LocalAiDiskShortfall.ModelCacheVolume => hardware.LocalAiDiskSpace!.ModelCacheAvailableBytes,
        _ => hardware.LocalAiDiskSpace?.AvailableBytes,
    };

    internal LocalInferenceEligibilityFailureCode CheckHostResources(HostHardwareInfo hardware, bool installed)
    {
        if (MinimumSystemMemoryBytes > 0)
        {
            if (hardware.TotalPhysicalMemoryBytes is null)
                return LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete;
            if (hardware.TotalPhysicalMemoryBytes < MinimumSystemMemoryBytes)
                return LocalInferenceEligibilityFailureCode.InsufficientSystemMemory;
        }
        // Existing receipts do not need room to download their already-installed files.
        if (!installed && MinimumFreeDiskBytes > 0)
        {
            if (hardware.LocalAiDiskSpace is null)
                return LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete;
            if (DiskShortfall(hardware) != LocalAiDiskShortfall.None)
                return LocalInferenceEligibilityFailureCode.InsufficientDiskSpace;
        }
        return LocalInferenceEligibilityFailureCode.None;
    }

    internal bool Fits(HostHardwareInfo hardware, bool installed = false) =>
        CheckHostResources(hardware, installed) == LocalInferenceEligibilityFailureCode.None &&
        hardware.Gpus.Any(gpu => gpu.Vendor == GpuVendor &&
            LocalInferenceQualificationPolicy.HasRuntimePrerequisites(gpu, Runtime) &&
            LocalInferenceQualificationPolicy.GetEffectiveTotalMemoryBytes(gpu) >= RequiredGpuMemoryBytes &&
            (installed || !LocalInferenceQualificationPolicy.IsNemotronBolt(Model) ||
                (LocalInferenceQualificationPolicy.IsQualifiedBoltGpu(gpu) &&
                 LocalInferenceQualificationPolicy.GetCurrentFreeMemoryBytes(hardware, gpu, Model) >= RequiredGpuMemoryBytes)));
}
