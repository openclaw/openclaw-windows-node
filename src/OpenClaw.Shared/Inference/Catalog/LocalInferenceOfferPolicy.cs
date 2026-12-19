// <summary>
// Narrows the catalog models that qualify on a PC down to the ones its model pickers list.
// Qualification (LocalInferenceEligibility) answers "can this model run here"; this policy
// answers "should it be shown as a choice", so an explicit request for a model that is not
// listed is still evaluated on its own merits. Every model that qualifies stays listed; the
// policy only picks which Inkling 2 Mini quantization and which Qwen4 quantization a PC
// lists. The model already configured on the PC is always kept, so a picker always shows
// the user's real choice.
// Usage:
//   IReadOnlyList<LocalInferencePlan> offered =
//       LocalInferenceOfferPolicy.Apply(hardware, qualifyingPlans, configuredModelId);
// </summary>

namespace OpenClaw.Shared.Inference.Catalog;

/// <summary>Decides which qualifying catalog plans a model picker lists for a host.</summary>
internal static class LocalInferenceOfferPolicy
{
    /// <summary>Returns the plans to list, in their original order.</summary>
    public static IReadOnlyList<LocalInferencePlan> Apply(
        HostHardwareInfo hardware,
        IReadOnlyList<LocalInferencePlan> qualifying,
        string? configuredModelId = null)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(qualifying);

        string? defaultModelId = LocalInferenceSelector.Select(hardware).Plan?.Model.Id;

        // On the 32 GB RTX Spark memory is shared with Windows, so UD-Q4_K_XL passes the
        // fit-test against the CUDA-visible total without really fitting: it is not listed
        // there. The models that SKU already listed stay.
        bool listLargerInkling = !IsSharedMemory32GbSparkOnly(hardware);
        // One Inkling 2 Mini choice per PC: where the larger quantization is listed, the
        // smaller one is listed only if it is this PC's default.
        bool largerInklingListed = listLargerInkling && qualifying.Any(
            plan => IsModel(plan, LocalModelCatalog.Inkling2MiniQ4KXlModelId));

        // One Qwen4 choice per PC: the 24 GB quantization is listed only where the
        // Q4_K_M recipe does not qualify. Like the larger Inkling, it passes the 32 GB RTX
        // Spark's fit-test without really fitting, so it is not listed there.
        bool listSmallerQwen4 = listLargerInkling && !qualifying.Any(
            plan => IsModel(plan, LocalModelCatalog.Qwen4_35BModelId));

        return qualifying
            .Where(plan => IsModel(plan, configuredModelId) || IsModel(plan, defaultModelId) ||
                IsListed(plan, listLargerInkling, largerInklingListed, listSmallerQwen4))
            .ToArray();
    }

    private static bool IsListed(
        LocalInferencePlan plan,
        bool listLargerInkling,
        bool largerInklingListed,
        bool listSmallerQwen4)
    {
        if (IsModel(plan, LocalModelCatalog.Inkling2MiniQ4KXlModelId))
            return listLargerInkling;
        if (IsModel(plan, LocalModelCatalog.Inkling2MiniIq3XxsModelId))
            return !largerInklingListed;
        if (IsModel(plan, LocalModelCatalog.Qwen4_35B_Iq4XsModelId))
            return listSmallerQwen4;
        // The full-context Qwen4 recipe is listed only where it is the default.
        return !IsModel(plan, LocalModelCatalog.Qwen4_35B_UnslothModelId);
    }

    private static bool IsSharedMemory32GbSparkOnly(HostHardwareInfo hardware) =>
        LocalInferenceSelector.FindRtxSpark(hardware) is { } sparkGpu &&
        RtxSparkInferenceSelector.Is32GbSku(sparkGpu) &&
        hardware.NvidiaGpus.All(gpu => gpu.IsRtxSpark);

    private static bool IsModel(LocalInferencePlan plan, string? modelId) =>
        string.Equals(plan.Model.Id, modelId, StringComparison.OrdinalIgnoreCase);
}
