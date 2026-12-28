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

    // The 32GB SKU has no lower boundary: its CUDA-visible total depends on the GPU
    // memory carveout (a real 32GB unit with a 12 GiB carveout reads 22.19e9 bytes), so
    // its recipe is chosen by what fits that total instead.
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
            _ when totalBytes < s_boundary32_48 => SelectLargestFittingProfile(
                LocalModelCatalog.Inkling2MiniIq3XxsModelId, totalBytes),
            _ when totalBytes < s_boundary48_64 => Recipe(LocalModelCatalog.Qwen4_35BModelId),
            _ => SelectLargestFittingSparkProfile(LocalModelCatalog.Qwen4_35BModelId, totalBytes),
        };
    }

    /// <summary>
    /// The model's largest RTX Spark profile whose requirement fits the CUDA-visible total,
    /// or its first general profile when none fits.
    /// </summary>
    private static (LocalModelInfo Model, LocalInferenceRunProfile Profile) SelectLargestFittingSparkProfile(
        string modelId,
        long totalBytes)
    {
        (LocalModelInfo model, LocalInferenceRunProfile general) = Recipe(modelId);
        LocalInferenceRunProfile? spark = LocalModelCatalog.GetRtxSparkProfiles(model).FirstOrDefault(profile =>
            LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile) <= totalBytes);
        return (model, spark ?? general);
    }

    /// <summary>
    /// The model's largest-context profile whose requirement fits the CUDA-visible total,
    /// or null when none fits. Total rather than free memory, so a busy GPU never changes
    /// the recommendation; setup round-trips the pick through here and gets the same profile.
    /// </summary>
    private static (LocalModelInfo Model, LocalInferenceRunProfile Profile)? SelectLargestFittingProfile(
        string modelId,
        long totalBytes)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)
            ?? throw new InvalidOperationException($"RTX Spark recipe '{modelId}' is missing from the catalog.");
        foreach (LocalInferenceRunProfile profile in LocalModelCatalog.GetProfiles(model))
        {
            if (LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile) <= totalBytes)
                return (model, profile);
        }

        return null;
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
    /// True for the 32GB SKU: any reading below the 32/48 boundary. Memory is shared with Windows there, so a recipe can pass the
    /// generic capacity fit-test against the CUDA-visible total without really fitting.
    /// </summary>
    internal static bool Is32GbSku(GpuInfo sparkGpu)
    {
        ArgumentNullException.ThrowIfNull(sparkGpu);
        long totalBytes = LocalInferenceQualificationPolicy.GetEffectiveTotalMemoryBytes(sparkGpu);
        return totalBytes > 0 && totalBytes < s_boundary32_48;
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
