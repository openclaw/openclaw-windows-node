// <summary>
// Evaluates whether a pinned local inference plan fits the observed hardware and runtime prerequisites.
// Stable total memory chooses capacity while free memory only reports launch readiness on RTX Spark, never a new model.
// Usage:
//   LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware, requestedModelId);
//   if (result.CanInstall) Install(result.Plan!);
// </summary>

namespace OpenClaw.Shared.Inference.Catalog;

/// <summary>Classifies whether a local inference plan can be installed or is temporarily busy.</summary>
public enum LocalInferenceEligibilityStatus
{
    Eligible = 0,
    EligibleButBusy = 1,
    Unsupported = 2,
}

/// <summary>Identifies the stable reason local inference cannot be selected or installed.</summary>
public enum LocalInferenceEligibilityFailureCode
{
    None = 0,
    CatalogSelectionFailed = 1,
    HardwareFactsIncomplete = 2,
    InsufficientGpuMemory = 3,
    DriverTooOld = 4,
    CudaCapabilityTooLow = 5,
    InsufficientSystemMemory = 6,
    InsufficientDiskSpace = 7,
    ModelNotQualifiedForDevice = 8,
}

/// <summary>Reports eligibility, the selected plan when available, and capacity evidence for presentation.</summary>
public sealed record LocalInferenceEligibilityResult(
    LocalInferenceEligibilityStatus Status,
    LocalInferenceEligibilityFailureCode FailureCode,
    LocalInferenceSelectionFailureCode SelectionFailureCode,
    LocalInferencePlan? Plan,
    GpuInfo? SelectedGpu,
    long RequiredTotalMemoryBytes,
    long? DetectedTotalMemoryBytes,
    long RequiredFreeMemoryBytes,
    long? AvailableFreeMemoryBytes,
    long RequiredSystemMemoryBytes = 0,
    long? DetectedSystemMemoryBytes = null,
    long RequiredDiskBytes = 0,
    long? AvailableDiskBytes = null,
    LocalAiDiskShortfall DiskShortfall = LocalAiDiskShortfall.None)
{
    /// <summary>Per-destination requirements for a disk refusal, including unequal split floors.</summary>
    public LocalAiDiskShortage? DiskShortage { get; init; }

    public bool CanInstall => Status is
        LocalInferenceEligibilityStatus.Eligible or
        LocalInferenceEligibilityStatus.EligibleButBusy;

    /// <summary>Bolt requires a currently fitting 128K-or-larger profile before fresh selection.</summary>
    public bool CanOffer => CanInstall &&
        (Plan is not { } plan || !LocalInferenceQualificationPolicy.IsNemotronBolt(plan.Model) ||
            (Status == LocalInferenceEligibilityStatus.Eligible &&
             plan.Profile.ContextTokens >= LocalModelCatalog.ReducedContextTokens));
}

/// <summary>
/// Applies catalog selection and hardware guardrails to determine local inference eligibility.
/// </summary>
public static class LocalInferenceEligibility
{
    public const long RuntimeWorkspaceReserveBytes = LocalModelCatalog.RuntimeWorkspaceReserveBytes;
    public static Version MinimumNvidiaDriverVersion { get; } = new(615, 0);

    /// <summary>Returns the GPU memory required by a model profile, including its runtime reservation.</summary>
    public static long GetRequiredMemoryBytes(
        LocalModelInfo model,
        LocalInferenceRunProfile profile) =>
        LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile);

    /// <summary>
    /// Device eligibility for deciding whether Local AI stays available, given the model
    /// already configured on this machine.
    /// </summary>
    /// <remarks>
    /// A SKU with no recommended default is a statement about what to install by default,
    /// not about what the device can run. Gating availability purely on the default pick
    /// would switch Local AI off on a setup rerun for a machine that already has a working
    /// configured model, so once a model is configured this reports on that model: a
    /// selection that still passes the full capacity fit-test is retained, and one that does
    /// not carries its own failure (unknown model, or the model name with its required and
    /// detected memory) rather than the SKU's generic no-recommendation reason. With no model
    /// configured, the device result stands and fresh setup is unchanged.
    /// </remarks>
    public static LocalInferenceEligibilityResult EvaluateForConfiguredAvailability(
        HostHardwareInfo hardware,
        string? configuredModelId,
        bool hasInstalledReceipt = false,
        LocalInferencePlan? installedPlan = null)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        LocalInferenceEligibilityResult device = Evaluate(hardware);
        if (!device.CanInstall && installedPlan?.Model.CustomRecipe is not null)
        {
            LocalInferenceEligibilityResult custom = EvaluateRecordedProfile(hardware, installedPlan);
            if (custom.CanInstall)
                return custom;
        }
        if (!device.CanInstall && hasInstalledReceipt && !string.IsNullOrWhiteSpace(configuredModelId) &&
            !LocalCustomModel.IsCustomId(configuredModelId))
        {
            LocalInferenceEligibilityResult installed = EvaluateInstalled(hardware, configuredModelId);
            if (installed.CanInstall)
                return installed;
        }
        if (device.CanInstall ||
            device.SelectionFailureCode != LocalInferenceSelectionFailureCode.NotRecommendedForSku ||
            string.IsNullOrWhiteSpace(configuredModelId))
        {
            return device;
        }

        return Evaluate(hardware, configuredModelId);
    }

    /// <summary>Selects and evaluates a catalog model against the supplied hardware snapshot.</summary>
    public static LocalInferenceEligibilityResult Evaluate(
        HostHardwareInfo hardware,
        string? requestedModelId = null)
    {
        ArgumentNullException.ThrowIfNull(hardware);

        return Evaluate(hardware, LocalInferenceSelector.Select(hardware, requestedModelId));
    }

    /// <summary>Evaluates a user-supplied Hugging Face model with the catalog capacity rules.</summary>
    public static LocalInferenceEligibilityResult EvaluateCustom(HostHardwareInfo hardware, LocalModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        return Evaluate(hardware, LocalInferenceSelector.SelectCustom(hardware, model));
    }

    /// <summary>
    /// The catalog models this PC can be offered, each with its selected plan: every model
    /// that qualifies, narrowed by <see cref="LocalInferenceOfferPolicy"/>. A qualifying
    /// <paramref name="configuredModelId"/> is always kept.
    /// </summary>
    public static IReadOnlyList<LocalInferencePlan> OfferedPlans(
        HostHardwareInfo hardware,
        Func<string, LocalInferenceEligibilityResult> evaluate,
        string? configuredModelId = null)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(evaluate);
        LocalInferencePlan[] qualifying = LocalModelCatalog.Models
            .Select(model => evaluate(model.Id))
            .Where(eligibility => eligibility.CanOffer && eligibility.Plan is not null)
            .Select(eligibility => eligibility.Plan!)
            .ToArray();
        return LocalInferenceOfferPolicy.Apply(hardware, qualifying, configuredModelId);
    }

    /// <summary>
    /// Evaluates the explicit model recorded by an existing installation receipt,
    /// including a retired model that is no longer offered for fresh selection.
    /// </summary>
    public static LocalInferenceEligibilityResult EvaluateInstalled(
        HostHardwareInfo hardware,
        string installedModelId)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        return Evaluate(hardware, LocalInferenceSelector.SelectInstalled(hardware, installedModelId), installed: true);
    }

    /// <summary>Rechecks an already-qualified receipt plan without selecting a different profile or adapter.</summary>
    public static LocalInferenceEligibilityResult EvaluateRecordedProfile(
        HostHardwareInfo hardware,
        LocalInferencePlan recordedPlan)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(recordedPlan);
        if (hardware.CpuArchitecture != recordedPlan.Runtime.Architecture)
            return Unsupported(LocalInferenceEligibilityFailureCode.CatalogSelectionFailed,
                LocalInferenceSelectionFailureCode.RuntimeUnavailable);
        return Evaluate(hardware, LocalInferenceSelectionResult.Selected(recordedPlan), installed: true);
    }

    private static LocalInferenceEligibilityResult Evaluate(
        HostHardwareInfo hardware,
        LocalInferenceSelectionResult selection,
        bool installed = false)
    {
        if (!selection.IsSelected || selection.Plan is null)
        {
            return Unsupported(
                LocalInferenceEligibilityFailureCode.CatalogSelectionFailed,
                selection.FailureCode);
        }

        LocalInferencePlan plan = selection.Plan;
        long requiredMemoryBytes = GetRequiredMemoryBytes(plan.Model, plan.Profile);
        // A plan bound to one adapter (an RTX Spark SKU recipe) must be assessed only
        // against that adapter. Ranking every NVIDIA GPU here would let the recipe
        // chosen for the Spark be reported against, and then launched on, a different
        // GPU on a mixed host.
        IEnumerable<GpuInfo> candidateGpus = plan.BoundGpuStableId is { Length: > 0 } boundId
            ? hardware.NvidiaGpus.Where(gpu => string.Equals(gpu.StableId, boundId, StringComparison.Ordinal))
            : hardware.NvidiaGpus;
        CandidateAssessment? selected = candidateGpus
            .Select(gpu => Assess(hardware, gpu, plan, requiredMemoryBytes))
            .OrderBy(candidate => StatusRank(candidate.Status))
            .ThenBy(candidate => DefinitivenessRank(candidate.FailureCode))
            .ThenByDescending(candidate => candidate.FreeMemoryBytes.HasValue)
            .ThenByDescending(candidate => candidate.FreeMemoryBytes ?? long.MinValue)
            .ThenByDescending(candidate => candidate.TotalMemoryBytes)
            .ThenBy(candidate => candidate.Gpu.StableId ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Gpu.Name, StringComparer.Ordinal)
            .FirstOrDefault();

        if (selected is null)
            return Unsupported(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete);

        var managedProfile = new LocalManagedInferenceProfile(plan.Runtime, plan.Model, plan.Profile);
        LocalInferenceEligibilityFailureCode resourceFailure = managedProfile.CheckHostResources(hardware, installed);
        bool resourcesBlocked = selected.Status != LocalInferenceEligibilityStatus.Unsupported &&
            resourceFailure != LocalInferenceEligibilityFailureCode.None;
        var shortfall = installed ? LocalAiDiskShortfall.None : managedProfile.DiskShortfall(hardware);
        long requiredDiskBytes = installed ? 0 : managedProfile.RequiredDiskBytes(hardware);

        // An idle discrete card already reads less free than total memory, so a low free reading
        // still ranks adapters but only reports RTX Spark as busy.
        LocalInferenceEligibilityStatus status =
            selected.Status == LocalInferenceEligibilityStatus.EligibleButBusy && !selected.Gpu.IsRtxSpark
                ? LocalInferenceEligibilityStatus.Eligible
                : selected.Status;

        return new LocalInferenceEligibilityResult(
            resourcesBlocked ? LocalInferenceEligibilityStatus.Unsupported : status,
            resourcesBlocked ? resourceFailure : selected.FailureCode,
            LocalInferenceSelectionFailureCode.None,
            plan,
            selected.Gpu,
            requiredMemoryBytes,
            selected.TotalMemoryBytes > 0 ? selected.TotalMemoryBytes : null,
            requiredMemoryBytes,
            selected.FreeMemoryBytes,
            managedProfile.MinimumSystemMemoryBytes,
            hardware.TotalPhysicalMemoryBytes,
            requiredDiskBytes,
            installed ? hardware.LocalAiDiskSpace?.AvailableBytes : managedProfile.AvailableDiskBytes(hardware),
            shortfall)
        {
            DiskShortage = resourcesBlocked && resourceFailure == LocalInferenceEligibilityFailureCode.InsufficientDiskSpace
                ? shortfall switch
                {
                    LocalAiDiskShortfall.SharedVolume => new(SharedBytes: requiredDiskBytes),
                    LocalAiDiskShortfall.RuntimeVolume => new(RuntimeBytes: requiredDiskBytes),
                    LocalAiDiskShortfall.ModelCacheVolume => new(ModelCacheBytes: requiredDiskBytes),
                    LocalAiDiskShortfall.BothVolumes => new(managedProfile.MinimumRuntimeDiskBytes, managedProfile.MinimumFreeDiskBytes),
                    _ => null,
                }
                : null,
        };
    }

    private static LocalInferenceEligibilityResult Unsupported(
        LocalInferenceEligibilityFailureCode failureCode,
        LocalInferenceSelectionFailureCode selectionFailureCode = LocalInferenceSelectionFailureCode.None,
        GpuInfo? selectedGpu = null) =>
        new(
            LocalInferenceEligibilityStatus.Unsupported,
            failureCode,
            selectionFailureCode,
            null,
            selectedGpu,
            0,
            selectedGpu is null ? null : LocalInferenceQualificationPolicy.GetEffectiveTotalMemoryBytes(selectedGpu),
            0,
            selectedGpu is null ? null : LocalInferenceQualificationPolicy.GetEffectiveFreeMemoryBytes(selectedGpu));

    private static CandidateAssessment Assess(
        HostHardwareInfo hardware,
        GpuInfo gpu,
        LocalInferencePlan plan,
        long requiredMemoryBytes)
    {
        LlamaRuntimeVariant runtime = plan.Runtime;
        long totalMemoryBytes = LocalInferenceQualificationPolicy.GetEffectiveTotalMemoryBytes(gpu);
        long? freeMemoryBytes = LocalInferenceQualificationPolicy.GetCurrentFreeMemoryBytes(hardware, gpu, plan.Model);
        bool isBolt = LocalInferenceQualificationPolicy.IsNemotronBolt(plan.Model);
        if (!LocalInferenceQualificationPolicy.HasCompleteFacts(gpu) ||
            (isBolt && (freeMemoryBytes is null || string.IsNullOrWhiteSpace(gpu.Name) ||
                string.Equals(gpu.Name, CudaHostHardwareProbe.UnidentifiedGpuName, StringComparison.Ordinal))))
        {
            return UnsupportedCandidate(
                gpu,
                LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete,
                totalMemoryBytes,
                freeMemoryBytes);
        }

        if (isBolt && !LocalInferenceQualificationPolicy.IsQualifiedBoltGpu(gpu))
        {
            return UnsupportedCandidate(
                gpu,
                LocalInferenceEligibilityFailureCode.ModelNotQualifiedForDevice,
                totalMemoryBytes,
                freeMemoryBytes);
        }

        if (gpu.CudaMajorVersion < runtime.CudaVersion.Major)
        {
            return UnsupportedCandidate(
                gpu,
                LocalInferenceEligibilityFailureCode.CudaCapabilityTooLow,
                totalMemoryBytes,
                freeMemoryBytes);
        }

        if (totalMemoryBytes < requiredMemoryBytes)
        {
            return UnsupportedCandidate(
                gpu,
                LocalInferenceEligibilityFailureCode.InsufficientGpuMemory,
                totalMemoryBytes,
                freeMemoryBytes);
        }

        LocalInferenceEligibilityStatus status =
            freeMemoryBytes is not null && freeMemoryBytes < requiredMemoryBytes
                ? LocalInferenceEligibilityStatus.EligibleButBusy
                : LocalInferenceEligibilityStatus.Eligible;
        return new CandidateAssessment(
            gpu,
            status,
            LocalInferenceEligibilityFailureCode.None,
            totalMemoryBytes,
            freeMemoryBytes);
    }

    private static CandidateAssessment UnsupportedCandidate(
        GpuInfo gpu,
        LocalInferenceEligibilityFailureCode failureCode,
        long totalMemoryBytes,
        long? freeMemoryBytes) =>
        new(
            gpu,
            LocalInferenceEligibilityStatus.Unsupported,
            failureCode,
            totalMemoryBytes,
            freeMemoryBytes);

    private static int StatusRank(LocalInferenceEligibilityStatus status) => status switch
    {
        LocalInferenceEligibilityStatus.Eligible => 0,
        LocalInferenceEligibilityStatus.EligibleButBusy => 1,
        _ => 2,
    };

    /// <summary>
    /// Ranks an inconclusive candidate ahead of a definitively incompatible one.
    /// A GPU whose facts could not be read might still work, so reporting the
    /// retryable state keeps recheck available instead of showing a permanent
    /// "this device cannot run Local AI" verdict from a different adapter.
    /// </summary>
    private static int DefinitivenessRank(LocalInferenceEligibilityFailureCode failureCode) =>
        failureCode == LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete ? 0 : 1;

    private sealed record CandidateAssessment(
        GpuInfo Gpu,
        LocalInferenceEligibilityStatus Status,
        LocalInferenceEligibilityFailureCode FailureCode,
        long TotalMemoryBytes,
        long? FreeMemoryBytes);
}
