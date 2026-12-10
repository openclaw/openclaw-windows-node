// <summary>
// Narrows the catalog models that qualify on a PC down to the ones its model pickers list.
// Qualification (LocalInferenceEligibility) answers "can this model run here"; this policy
// answers "should it be shown as a choice", so an explicit request for a model that is not
// listed is still evaluated on its own merits. The model already configured on the PC stays
// listed while it qualifies, so a picker always shows the user's real choice.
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

        LocalInferencePlan? defaultPlan = LocalInferenceSelector.Select(hardware).Plan;
        string? defaultModelId = defaultPlan?.Model.Id;
        // Narrow only to a default that is itself listed. When it does not qualify (an old
        // driver for its runtime), the PC keeps every choice it could already run.
        if (qualifying.Any(plan => IsModel(plan, defaultModelId)) && OffersOnlyDefault(hardware, defaultPlan!))
        {
            return qualifying
                .Where(plan => IsModel(plan, defaultModelId) || IsModel(plan, configuredModelId))
                .ToArray();
        }

        // One Inkling 2 Mini choice per PC: where the larger quantization qualifies, the
        // smaller one is listed only if it is this PC's default or its configured model.
        bool largerInklingQualifies = qualifying.Any(
            plan => IsModel(plan, LocalModelCatalog.Inkling2MiniQ4KXlModelId));
        return qualifying
            .Where(plan => !largerInklingQualifies ||
                !IsModel(plan, LocalModelCatalog.Inkling2MiniIq3XxsModelId) ||
                IsModel(plan, defaultModelId) ||
                IsModel(plan, configuredModelId))
            .ToArray();
    }

    // The 32 GB RTX Spark lists only its recipe; a discrete GPU beside it keeps the generic
    // choices it could already run. On a discrete GPU, Inkling 2 Mini UD-IQ3_XXS becomes the
    // default only where no higher-priority recipe fits (16 to 20 GiB cards), and there it is
    // the only choice too.
    private static bool OffersOnlyDefault(HostHardwareInfo hardware, LocalInferencePlan defaultPlan)
    {
        if (LocalInferenceSelector.FindRtxSpark(hardware) is { } sparkGpu &&
            RtxSparkInferenceSelector.OffersOnlyDefault(sparkGpu) &&
            hardware.NvidiaGpus.All(gpu => gpu.IsRtxSpark))
        {
            return true;
        }

        return defaultPlan.BoundGpuStableId is null &&
            IsModel(defaultPlan, LocalModelCatalog.Inkling2MiniIq3XxsModelId);
    }

    private static bool IsModel(LocalInferencePlan plan, string? modelId) =>
        string.Equals(plan.Model.Id, modelId, StringComparison.OrdinalIgnoreCase);
}
