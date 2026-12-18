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
    /// Room the runtime destination needs: the runtime itself and the compatibility copy
    /// of the first weights file. Measured b13075 CUDA runtimes are under 0.3 GB unpacked.
    /// </summary>
    internal const long RuntimeDiskReserveBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Free space the runtime destination needs. A single-file model's compatibility copy is
    /// the whole model, so it keeps the model's floor. A split model copies only its first
    /// split, which is small for a metadata-only split.
    /// </summary>
    public long MinimumRuntimeDiskBytes => Model.WeightShards.IsDefaultOrEmpty
        ? MinimumFreeDiskBytes
        : Math.Min(MinimumFreeDiskBytes, checked(Model.Weights.SizeBytes + RuntimeDiskReserveBytes));

    /// <summary>The destination that lacks room for this profile, or None when it fits or disk facts are unknown.</summary>
    public LocalAiDiskShortfall DiskShortfall(HostHardwareInfo hardware) =>
        hardware.LocalAiDiskSpace?.Shortfall(MinimumRuntimeDiskBytes, MinimumFreeDiskBytes) ?? LocalAiDiskShortfall.None;

    /// <summary>
    /// The free space to report. When only one of two separate volumes is short, this is
    /// that volume's own requirement, so the user is not asked to free the other's.
    /// </summary>
    public long RequiredDiskBytes(HostHardwareInfo hardware) => DiskShortfall(hardware) switch
    {
        LocalAiDiskShortfall.RuntimeVolume => MinimumRuntimeDiskBytes,
        LocalAiDiskShortfall.ModelCacheVolume => MinimumFreeDiskBytes,
        _ => hardware.LocalAiDiskSpace?.RequiredBytes(MinimumRuntimeDiskBytes, MinimumFreeDiskBytes) ?? MinimumFreeDiskBytes,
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
            // Installation keeps the cached model, plus the runtime and a compatibility copy
            // of the first weights file. Their reserves add up when they share a volume.
            if (!hardware.LocalAiDiskSpace.Fits(MinimumRuntimeDiskBytes, MinimumFreeDiskBytes))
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
