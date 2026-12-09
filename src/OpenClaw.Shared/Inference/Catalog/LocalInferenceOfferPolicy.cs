// <summary>
// Narrows the catalog models that qualify on a PC down to the ones its model pickers list.
// Qualification (LocalInferenceEligibility) answers "can this model run here"; this policy
// answers "should it be shown as a choice", so an explicit request for a model that is not
// listed is still evaluated on its own merits.
// Usage:
//   IReadOnlyList<LocalInferencePlan> offered = LocalInferenceOfferPolicy.Apply(hardware, qualifyingPlans);
// </summary>

namespace OpenClaw.Shared.Inference.Catalog;

/// <summary>Decides which qualifying catalog plans a model picker lists for a host.</summary>
internal static class LocalInferenceOfferPolicy
{
    /// <summary>Returns the plans to list, in their original order.</summary>
    public static IReadOnlyList<LocalInferencePlan> Apply(
        HostHardwareInfo hardware,
        IReadOnlyList<LocalInferencePlan> qualifying)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(qualifying);

        string? defaultModelId = LocalInferenceSelector.Select(hardware).Plan?.Model.Id;
        if (OffersOnlyDefault(hardware))
            return qualifying.Where(plan => IsModel(plan, defaultModelId)).ToArray();

        // One Inkling 2 Mini choice per PC: where the larger quantization qualifies, the
        // smaller one is listed only if it is this PC's default.
        bool largerInklingQualifies = qualifying.Any(
            plan => IsModel(plan, LocalModelCatalog.Inkling2MiniQ4KXlModelId));
        return qualifying
            .Where(plan => !largerInklingQualifies ||
                !IsModel(plan, LocalModelCatalog.Inkling2MiniIq3XxsModelId) ||
                IsModel(plan, defaultModelId))
            .ToArray();
    }

    // A discrete GPU beside the Spark keeps the generic choices it could already run.
    private static bool OffersOnlyDefault(HostHardwareInfo hardware) =>
        LocalInferenceSelector.FindRtxSpark(hardware) is { } sparkGpu &&
        RtxSparkInferenceSelector.OffersOnlyDefault(sparkGpu) &&
        hardware.NvidiaGpus.All(gpu => gpu.IsRtxSpark);

    private static bool IsModel(LocalInferencePlan plan, string? modelId) =>
        string.Equals(plan.Model.Id, modelId, StringComparison.OrdinalIgnoreCase);
}
