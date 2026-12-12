namespace OpenClaw.Shared.Inference.Catalog;

/// <summary>
/// Default-recipe routing for RTX Spark, a unified-memory SKU where "total
/// CUDA-visible memory" identifies the physical memory SKU rather than a
/// discrete GPU's VRAM. RTX Spark bypasses the generic priority/fit-test
/// default pick (<see cref="LocalInferenceSelector"/>) in favor of a fixed
/// SKU-to-recipe table NVIDIA specified for this hardware. Runtime/driver
/// eligibility is still assessed uniformly afterward by
/// <see cref="LocalInferenceEligibility"/> for both paths.
/// </summary>
internal static class RtxSparkInferenceSelector
{
    // Empirically confirmed on real RTX Spark hardware: a 48GB-SKU unit's
    // cuMemGetInfo total reads ~48.59e9 bytes (~45.25 GiB), tracking the
    // nominal decimal-GB SKU size closely. This is NOT what nvidia-smi's "FB
    // Memory Usage" (NVML) or Windows' "Total Physical Memory" report on the
    // same box -- both read far lower on Spark's unified-memory design and
    // must never be used for SKU classification; only GpuInfo.GpuVisibleMemoryBytes
    // (CudaHostHardwareProbe's cuMemGetInfo reading) is reliable here.
    // Boundaries are geometric midpoints between nominal decimal-GB SKU
    // sizes; only the 48GB boundary is hardware-verified today.
    private const long DecimalGigabyte = 1_000_000_000L;

    // Below the smallest shipping SKU (32GB) nothing is recommended: the 32GB recipe
    // itself would not fit.
    private static readonly long s_boundary16_32 = GeometricMidpointBytes(16, 32);
    private static readonly long s_boundary32_48 = GeometricMidpointBytes(32, 48);
    private static readonly long s_boundary48_64 = GeometricMidpointBytes(48, 64);
    private static readonly long s_boundary64_128 = GeometricMidpointBytes(64, 128);

    /// <summary>
    /// Returns the default (model, profile) pick for a detected RTX Spark
    /// GPU, or null when this SKU has no recommended local model.
    /// </summary>
    internal static (LocalModelInfo Model, LocalInferenceRunProfile Profile)? SelectDefault(GpuInfo sparkGpu)
    {
        ArgumentNullException.ThrowIfNull(sparkGpu);
        long totalBytes = LocalInferenceQualificationPolicy.GetEffectiveTotalMemoryBytes(sparkGpu);

        return totalBytes switch
        {
            _ when totalBytes < s_boundary16_32 => null, // smaller than any shipping SKU: no local AI recommended
            _ when totalBytes < s_boundary32_48 => Recipe(
                LocalModelCatalog.Inkling2MiniIq3XxsModelId,
                LocalModelCatalog.Inkling2MiniRecipeProfileId),
            _ => Recipe(LocalModelCatalog.Qwen4_35BModelId),
        };
    }

    /// <summary>
    /// Returns the pick this SKU recommended before Qwen4, or null for the 32GB SKU
    /// (which had no earlier recommendation). Installs of that model recorded this
    /// profile and GPU binding, so selecting the model again must reproduce them for
    /// repair and runtime upgrades to match.
    /// </summary>
    internal static (LocalModelInfo Model, LocalInferenceRunProfile Profile)? SelectFormerDefault(GpuInfo sparkGpu)
    {
        ArgumentNullException.ThrowIfNull(sparkGpu);
        long totalBytes = LocalInferenceQualificationPolicy.GetEffectiveTotalMemoryBytes(sparkGpu);

        return totalBytes switch
        {
            _ when totalBytes < s_boundary32_48 => null,
            _ when totalBytes < s_boundary48_64 => Recipe(LocalModelCatalog.Qwen35B_Q4KSModelId),
            _ when totalBytes < s_boundary64_128 => Recipe(LocalModelCatalog.Qwen38_27BModelId, ReducedQ8_0ProfileId),
            _ => Recipe(LocalModelCatalog.Qwen38_27B_DFlashModelId),
        };
    }

    /// <summary>
    /// True for the 32GB SKU, whose recommended recipe is the only model offered. Memory is
    /// shared with Windows there, so the larger recipes that pass the generic capacity
    /// fit-test against the CUDA-visible total are not options on this SKU.
    /// </summary>
    internal static bool OffersOnlyDefault(GpuInfo sparkGpu)
    {
        ArgumentNullException.ThrowIfNull(sparkGpu);
        long totalBytes = LocalInferenceQualificationPolicy.GetEffectiveTotalMemoryBytes(sparkGpu);
        return totalBytes >= s_boundary16_32 && totalBytes < s_boundary32_48;
    }

    private const string ReducedQ8_0ProfileId = "ctx-131072-q8_0";

    private static (LocalModelInfo, LocalInferenceRunProfile) Recipe(string modelId, string? profileId = null)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)
            ?? throw new InvalidOperationException($"RTX Spark recipe '{modelId}' is missing from the catalog.");
        LocalInferenceRunProfile profile = profileId is null
            ? LocalModelCatalog.GetProfiles(model)[0]
            : LocalModelCatalog.FindProfile(model, profileId)
                ?? throw new InvalidOperationException($"RTX Spark recipe '{modelId}' is missing profile '{profileId}'.");
        return (model, profile);
    }

    private static long GeometricMidpointBytes(int lowerNominalGb, int upperNominalGb) =>
        (long)(Math.Sqrt((double)lowerNominalGb * upperNominalGb) * DecimalGigabyte);
}
