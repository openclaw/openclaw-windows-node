using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using static OpenClaw.Shared.Tests.Inkling2TestHardware;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// Where Inkling 2 Mini becomes the default (the 32 GB RTX Spark SKU and 16 GB discrete GPUs),
/// where it is only an option, and which Inkling quantization each model picker lists.
/// </summary>
public class Inkling2TierRoutingTests
{
    private const string RecipeProfileId = "ctx-131072-q8_0";
    private const string ReducedProfileId = "ctx-65536-q8_0";

    [Fact]
    public void Spark32GbSku_DefaultsToIq3XxsAtTheRecipeProfileBoundToTheSpark()
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(Host(RuntimeArchitecture.Arm64, Spark(30)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, result.Plan?.Model.Id);
        Assert.Equal(RecipeProfileId, result.Plan?.Profile.Id);
        Assert.Equal(LlamaRuntimeCatalog.Cuda135Arm64RuntimeId, result.Plan?.Runtime.Id);
        Assert.Equal(SparkId, result.Plan?.BoundGpuStableId);
        Assert.Equal(SparkId, result.SelectedGpu?.StableId);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Default, result.Plan?.ModelSelectionOrigin);
        Assert.Equal(Required(Iq3, RecipeProfileId), result.RequiredTotalMemoryBytes);
    }

    [Fact]
    public void Spark32GbSku_RecommendationRoundTripsAsAnExplicitRequest()
    {
        // Setup persists the recommended id and passes it back explicitly; the SKU's recipe
        // profile and adapter binding must survive that, not the generic largest-fit pick.
        HostHardwareInfo hardware = Host(
            RuntimeArchitecture.Arm64,
            Spark(30),
            Discrete(80 * GiB, stableId: "GPU-big"));

        LocalInferenceEligibilityResult recommended = LocalInferenceEligibility.Evaluate(hardware);
        LocalInferenceEligibilityResult roundTripped =
            LocalInferenceEligibility.Evaluate(hardware, recommended.Plan!.Model.Id);

        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, roundTripped.Plan?.Model.Id);
        Assert.Equal(RecipeProfileId, roundTripped.Plan?.Profile.Id);
        Assert.Equal(SparkId, roundTripped.Plan?.BoundGpuStableId);
        Assert.Equal(SparkId, roundTripped.SelectedGpu?.StableId);
        Assert.Equal(LlamaRuntimeCatalog.Cuda135Arm64RuntimeId, roundTripped.Plan?.Runtime.Id);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Explicit, roundTripped.Plan?.ModelSelectionOrigin);
    }

    [Theory]
    [InlineData(45, LocalModelCatalog.Qwen35B_Q4KSModelId)]
    [InlineData(62, LocalModelCatalog.Qwen38_27BModelId)]
    [InlineData(120, LocalModelCatalog.Qwen38_27B_DFlashModelId)]
    public void LargerSparkSkus_KeepTheirDefaultsAndStableRuntime(long totalGiB, string expectedModelId)
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(Host(RuntimeArchitecture.Arm64, Spark(totalGiB)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(expectedModelId, result.Plan?.Model.Id);
        Assert.Equal(LlamaRuntimeCatalog.Arm64RuntimeId, result.Plan?.Runtime.Id);
        Assert.Equal(SparkId, result.Plan?.BoundGpuStableId);
    }

    [Fact]
    public void SparkBelowThe32GbSku_HasNoRecommendation()
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(Host(RuntimeArchitecture.Arm64, Spark(16)));

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceSelectionFailureCode.NotRecommendedForSku, result.SelectionFailureCode);
        Assert.Null(result.Plan);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(null)]
    public void Spark32GbSkuOnADriverBelowCuda135_HasNoRecommendationAsBeforeInkling(int? cudaMinor)
    {
        // Without the recipe's runtime, the 32 GB SKU keeps its earlier behavior: no
        // recommended model, and a picker that lists everything that qualifies.
        HostHardwareInfo hardware = Host(RuntimeArchitecture.Arm64, Spark(30, cudaMinor));

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);
        LocalInferenceEligibilityResult availability =
            LocalInferenceEligibility.EvaluateForConfiguredAvailability(hardware, configuredModelId: null);

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceSelectionFailureCode.NotRecommendedForSku, result.SelectionFailureCode);
        Assert.Null(result.Plan);
        Assert.False(availability.CanInstall);
        Assert.Equal(LocalInferenceSelectionFailureCode.NotRecommendedForSku, availability.SelectionFailureCode);
        string[] offered = OfferedModelIds(hardware);
        Assert.NotEmpty(offered);
        Assert.Equal(QualifyingModelIds(hardware), offered);
        Assert.DoesNotContain(offered, LocalModelCatalog.IsInkling2Mini);
    }

    [Fact]
    public void Spark32GbSkuBesideADiscreteGpuOnACuda134Driver_DefaultsToTheDiscreteGpusGenericPick()
    {
        HostHardwareInfo hardware = Host(
            RuntimeArchitecture.Arm64,
            Spark(30, cudaMinor: 4),
            Discrete(32 * GiB, cudaMinor: 4, stableId: "GPU-5090"));
        LocalInferencePlan? discreteOnly = LocalInferenceSelector
            .Select(Host(RuntimeArchitecture.Arm64, Discrete(32 * GiB, cudaMinor: 4, stableId: "GPU-5090")))
            .Plan;

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen38_27BModelId, discreteOnly?.Model.Id);
        Assert.Equal(discreteOnly?.Model.Id, result.Plan?.Model.Id);
        Assert.Equal(discreteOnly?.Profile.Id, result.Plan?.Profile.Id);
        Assert.Null(result.Plan?.BoundGpuStableId);
        Assert.Equal("GPU-5090", result.SelectedGpu?.StableId);
        Assert.Equal(QualifyingModelIds(hardware), OfferedModelIds(hardware));
    }

    [Fact]
    public void Spark32GbSkuOnACuda134Driver_KeepsAConfiguredModelThatStillRuns()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.Arm64, Spark(30, cudaMinor: 4));

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.EvaluateForConfiguredAvailability(
            hardware,
            LocalModelCatalog.Qwen27BModelId);

        Assert.True(result.CanInstall);
        Assert.Equal(LocalModelCatalog.Qwen27BModelId, result.Plan?.Model.Id);
        Assert.Equal(LlamaRuntimeCatalog.Arm64RuntimeId, result.Plan?.Runtime.Id);
    }

    [Fact]
    public void Discrete16GiB_DefaultsToIq3XxsAtTheReducedProfile()
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(Host(RuntimeArchitecture.X64, Discrete(16 * GiB)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, result.Plan?.Model.Id);
        Assert.Equal(ReducedProfileId, result.Plan?.Profile.Id);
        Assert.Equal(LlamaRuntimeCatalog.Cuda135X64RuntimeId, result.Plan?.Runtime.Id);
        Assert.Null(result.Plan?.BoundGpuStableId);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Default, result.Plan?.ModelSelectionOrigin);
    }

    [Fact]
    public void Discrete16GiBOnACuda134Driver_FallsBackToBonsai()
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(Host(RuntimeArchitecture.X64, Discrete(16 * GiB, cudaMinor: 4)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Bonsai2ModelId, result.Plan?.Model.Id);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void Arm64NonSparkGpuOnACuda134DriverWhereNothingFits_KeepsTheFallbackFromBeforeInkling(long totalGiB)
    {
        // On ARM64 Inkling 2 Mini UD-IQ3_XXS is the smallest download, but a driver below
        // CUDA 13.5 cannot load its runtime. The no-fit fallback must not name it (which
        // would also turn the 16 GiB reason into a driver update): it stays the smallest
        // model the driver can run, with the GPU memory reason.
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.Arm64, Discrete(totalGiB * GiB, cudaMinor: 4)));

        Assert.Equal(LocalInferenceEligibilityStatus.Unsupported, result.Status);
        Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientGpuMemory, result.FailureCode);
        Assert.Equal(LocalModelCatalog.Qwen38_27BModelId, result.Plan?.Model.Id);
        Assert.Equal(LlamaRuntimeCatalog.Arm64RuntimeId, result.Plan?.Runtime.Id);
    }

    [Fact]
    public void Discrete24GiB_KeepsQwen38AsTheDefault()
    {
        LocalInferenceEligibilityResult result =
            LocalInferenceEligibility.Evaluate(Host(RuntimeArchitecture.X64, Discrete(24 * GiB)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen38_27BModelId, result.Plan?.Model.Id);
    }

    [Fact]
    public void Discrete12GiB_CannotRunInkling()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(12 * GiB));

        Assert.NotEqual(
            LlamaRuntimeCatalog.Cuda135RuntimeFamily,
            LocalInferenceEligibility.Evaluate(hardware).Plan?.Model.RuntimeFamily);
        foreach (string modelId in new[] { LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalModelCatalog.Inkling2MiniQ4KXlModelId })
        {
            LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware, modelId);
            Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientGpuMemory, result.FailureCode);
            Assert.Equal(ReducedProfileId, result.Plan?.Profile.Id);
        }
    }

    [Fact]
    public void ExplicitQ4KXl_PicksTheLargestProfileThatFits()
    {
        HostHardwareInfo small = Host(RuntimeArchitecture.X64, Discrete(Required(Q4, RecipeProfileId) - 1));
        HostHardwareInfo large = Host(RuntimeArchitecture.X64, Discrete(Required(Q4, RecipeProfileId)));

        Assert.Equal(ReducedProfileId,
            LocalInferenceEligibility.Evaluate(small, LocalModelCatalog.Inkling2MiniQ4KXlModelId).Plan?.Profile.Id);
        Assert.Equal(RecipeProfileId,
            LocalInferenceEligibility.Evaluate(large, LocalModelCatalog.Inkling2MiniQ4KXlModelId).Plan?.Profile.Id);
    }

    [Fact]
    public void Q4KXl_IsNeverTheGenericDefaultEvenWhereOnlyInklingFits()
    {
        // Only the Inkling recipes fit this card (the Qwen recipes need more); Q4_K_XL is an
        // explicit alternative with priority 0, so the default stays UD-IQ3_XXS.
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(Required(Q4, ReducedProfileId)));
        Assert.True(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Inkling2MiniQ4KXlModelId).CanInstall);

        LocalInferencePlan? plan = LocalInferenceSelector.Select(hardware).Plan;

        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, plan?.Model.Id);
        Assert.Equal(RecipeProfileId, plan?.Profile.Id);
    }

    [Fact]
    public void OfferedOn32GbSpark_KeepsEveryQualifyingModelButQ4KXl()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.Arm64, Spark(30));
        // UD-Q4_K_XL passes the raw fit-test against the CUDA-visible total here, but memory
        // is shared with Windows on this SKU, so it is not listed. Every other model that
        // qualifies stays, as before Inkling.
        Assert.True(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Inkling2MiniQ4KXlModelId).CanOffer);
        Assert.True(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Qwen38_27BModelId).CanOffer);

        string[] offered = OfferedModelIds(hardware);

        Assert.Equal(
            QualifyingModelIds(hardware).Where(id => id != LocalModelCatalog.Inkling2MiniQ4KXlModelId),
            offered);
        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.Contains(LocalModelCatalog.Qwen38_27BModelId, offered);
    }

    [Fact]
    public void OfferedOn32GbSpark_KeepsAConfiguredQ4KXl()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.Arm64, Spark(30));

        Assert.Contains(
            LocalModelCatalog.Inkling2MiniQ4KXlModelId,
            OfferedModelIds(hardware, LocalModelCatalog.Inkling2MiniQ4KXlModelId));
    }

    [Fact]
    public void OfferedOn32GbSpark_KeepsAConfiguredModelThatStillQualifies()
    {
        // A model chosen before Inkling existed stays listed, so the picker shows it rather
        // than silently displaying the default while the configuration holds another model.
        HostHardwareInfo hardware = Host(RuntimeArchitecture.Arm64, Spark(30));
        Assert.True(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Qwen27BModelId).CanOffer);
        string[] catalogOrder = LocalModelCatalog.Models.Select(model => model.Id).ToArray();

        string[] offered = OfferedModelIds(hardware, LocalModelCatalog.Qwen27BModelId);

        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.Contains(LocalModelCatalog.Qwen27BModelId, offered);
        int[] positions = offered.Select(id => Array.IndexOf(catalogOrder, id)).ToArray();
        Assert.Equal(positions.Order(), positions);
    }

    [Fact]
    public void OfferedOnDiscrete16GiB_DoesNotAddAConfiguredModelThatNoLongerQualifies()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(16 * GiB));
        Assert.False(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Qwen38_27BModelId).CanOffer);

        string[] offered = OfferedModelIds(hardware, LocalModelCatalog.Qwen38_27BModelId);

        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.DoesNotContain(LocalModelCatalog.Qwen38_27BModelId, offered);
    }

    [Fact]
    public void OfferedOnDiscrete24GiB_KeepsAConfiguredIq3XxsBesideQ4KXl()
    {
        string[] offered = OfferedModelIds(
            Host(RuntimeArchitecture.X64, Discrete(24 * GiB)),
            LocalModelCatalog.Inkling2MiniIq3XxsModelId);

        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.Contains(LocalModelCatalog.Inkling2MiniQ4KXlModelId, offered);
    }

    [Fact]
    public void OfferedOnDiscrete16GiB_KeepsEveryQualifyingModelWithIq3XxsAsTheDefault()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(16 * GiB));
        // Bonsai still qualifies here and stays a choice next to the new default.
        Assert.True(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Bonsai2ModelId).CanOffer);

        string[] offered = OfferedModelIds(hardware);

        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalInferenceSelector.Select(hardware).Plan?.Model.Id);
        Assert.Equal(QualifyingModelIds(hardware), offered);
        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.Contains(LocalModelCatalog.Bonsai2ModelId, offered);
    }

    [Fact]
    public void OfferedOnDiscrete16GiBOnACuda134Driver_IsEverythingThatQualifiesWithBonsaiAsTheDefault()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(16 * GiB, cudaMinor: 4));

        string[] offered = OfferedModelIds(hardware);

        Assert.Equal(LocalModelCatalog.Bonsai2ModelId, LocalInferenceSelector.Select(hardware).Plan?.Model.Id);
        Assert.Equal(QualifyingModelIds(hardware), offered);
        Assert.Contains(LocalModelCatalog.Bonsai2ModelId, offered);
        Assert.DoesNotContain(offered, LocalModelCatalog.IsInkling2Mini);
    }

    [Fact]
    public void Discrete20GiB_DefaultsToIq3XxsBecauseQwen38DoesNotFit()
    {
        // 20 GB workstation cards (RTX 4000 Ada, RTX A4500) cannot hold Qwen3.8 27B either.
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(20 * GiB));
        Assert.False(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Qwen38_27BModelId).CanOffer);

        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware);

        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, result.Plan?.Model.Id);
        Assert.Equal(RecipeProfileId, result.Plan?.Profile.Id);
        Assert.Equal(QualifyingModelIds(hardware), OfferedModelIds(hardware));
    }

    [Fact]
    public void Discrete24GiB_FitsQ4KXlAtTheRecipeProfileAsAnOption()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(24 * GiB));

        LocalInferenceEligibilityResult q4 =
            LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Inkling2MiniQ4KXlModelId);

        Assert.True(q4.CanOffer);
        Assert.Equal(RecipeProfileId, q4.Plan?.Profile.Id);
        Assert.Equal(LocalModelCatalog.Qwen38_27BModelId, LocalInferenceSelector.Select(hardware).Plan?.Model.Id);
        Assert.Contains(LocalModelCatalog.Qwen38_27BModelId, OfferedModelIds(hardware));
        Assert.Contains(LocalModelCatalog.Inkling2MiniQ4KXlModelId, OfferedModelIds(hardware));
    }

    [Fact]
    public void OfferedOn32GbSparkBesideADiscreteGpu_KeepsTheGenericChoices()
    {
        HostHardwareInfo hardware = Host(
            RuntimeArchitecture.Arm64,
            Spark(30),
            Discrete(32 * GiB, stableId: "GPU-5090"));

        string[] offered = OfferedModelIds(hardware);

        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered); // still this host's default
        Assert.Contains(LocalModelCatalog.Inkling2MiniQ4KXlModelId, offered);
        Assert.Contains(LocalModelCatalog.Qwen38_27BModelId, offered);
    }

    [Theory]
    [InlineData(45, LocalModelCatalog.Qwen35B_Q4KSModelId)]
    [InlineData(62, LocalModelCatalog.Qwen38_27BModelId)]
    [InlineData(120, LocalModelCatalog.Qwen38_27B_DFlashModelId)]
    public void OfferedOnLargerSparkSkus_ListsQ4KXlButNotIq3Xxs(long totalGiB, string defaultModelId)
    {
        string[] offered = OfferedModelIds(Host(RuntimeArchitecture.Arm64, Spark(totalGiB)));

        Assert.Contains(defaultModelId, offered);
        Assert.Contains(LocalModelCatalog.Inkling2MiniQ4KXlModelId, offered);
        Assert.DoesNotContain(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
    }

    [Fact]
    public void OfferedOnDiscrete24GiB_ListsQ4KXlButNotIq3Xxs()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(24 * GiB));
        Assert.True(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Inkling2MiniIq3XxsModelId).CanOffer);

        string[] offered = OfferedModelIds(hardware);

        Assert.Contains(LocalModelCatalog.Qwen38_27BModelId, offered);
        Assert.Contains(LocalModelCatalog.Inkling2MiniQ4KXlModelId, offered);
        Assert.DoesNotContain(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
    }

    [Fact]
    public void OfferedOnDiscrete16GiB_ListsIq3XxsButNotQ4KXl()
    {
        string[] offered = OfferedModelIds(Host(RuntimeArchitecture.X64, Discrete(16 * GiB)));

        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.DoesNotContain(LocalModelCatalog.Inkling2MiniQ4KXlModelId, offered);
    }

    [Fact]
    public void OfferedOnDiscrete12GiB_ListsNoInkling()
    {
        string[] offered = OfferedModelIds(Host(RuntimeArchitecture.X64, Discrete(12 * GiB)));

        Assert.DoesNotContain(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.DoesNotContain(LocalModelCatalog.Inkling2MiniQ4KXlModelId, offered);
    }

    [Fact]
    public void OfferedOnACuda134Driver_ListsNoInkling()
    {
        string[] offered = OfferedModelIds(Host(RuntimeArchitecture.X64, Discrete(24 * GiB, cudaMinor: 4)));

        Assert.Contains(LocalModelCatalog.Qwen38_27BModelId, offered);
        Assert.DoesNotContain(LocalModelCatalog.Inkling2MiniIq3XxsModelId, offered);
        Assert.DoesNotContain(LocalModelCatalog.Inkling2MiniQ4KXlModelId, offered);
    }

    [Fact]
    public void OfferedWhereIq3XxsIsTheDefaultAndQ4KXlAlsoFits_ListsBoth()
    {
        // A card that holds Q4_K_XL's reduced profile but none of the higher-priority Qwen
        // recipes: UD-IQ3_XXS is this PC's default, and Q4_K_XL stays a choice beside it.
        long totalBytes = Required(Q4, ReducedProfileId);
        long smallestHigherPriorityRecipe = LocalModelCatalog.Models
            .Where(model => model.RecommendationPriority > Iq3.RecommendationPriority)
            .SelectMany(model => LocalModelCatalog.GetProfiles(model)
                .Select(profile => LocalInferenceEligibility.GetRequiredMemoryBytes(model, profile)))
            .Min();
        Assert.True(totalBytes < smallestHigherPriorityRecipe);
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(totalBytes));
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalInferenceSelector.Select(hardware).Plan?.Model.Id);

        Assert.True(LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Inkling2MiniQ4KXlModelId).CanOffer);

        Assert.Equal(QualifyingModelIds(hardware), OfferedModelIds(hardware));
        Assert.Contains(LocalModelCatalog.Inkling2MiniIq3XxsModelId, OfferedModelIds(hardware));
        Assert.Contains(LocalModelCatalog.Inkling2MiniQ4KXlModelId, OfferedModelIds(hardware));
    }

    [Fact]
    public void OfferedPlans_KeepsCatalogOrderAndThePlansEvaluated()
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, Discrete(24 * GiB));
        var evaluatedIds = new List<string>();
        var plans = new Dictionary<string, LocalInferencePlan?>();

        IReadOnlyList<LocalInferencePlan> offered = LocalInferenceEligibility.OfferedPlans(hardware, id =>
        {
            evaluatedIds.Add(id);
            LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(hardware, id);
            plans[id] = result.Plan;
            return result;
        });

        string[] catalogOrder = LocalModelCatalog.Models.Select(model => model.Id).ToArray();
        Assert.Equal(catalogOrder, evaluatedIds);
        Assert.All(offered, plan => Assert.Same(plans[plan.Model.Id], plan));
        int[] positions = offered.Select(plan => Array.IndexOf(catalogOrder, plan.Model.Id)).ToArray();
        Assert.Equal(positions.Order(), positions);
    }
}
