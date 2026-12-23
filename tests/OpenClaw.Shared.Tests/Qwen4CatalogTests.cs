using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

public class Qwen4CatalogTests
{
    private const long PerLayerEmbeddingBytes = 11_520_258_048;

    [Fact]
    public void Qwen4_PinsAllWeightSplitsTheMtpHeadAndTheVisionProjector()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;

        Assert.Equal("Qwen4-35B-A3B-Q4_K_M-00001-of-00003.gguf", model.Weights.RelativePath);
        Assert.Equal(
            ["Qwen4-35B-A3B-Q4_K_M-00002-of-00003.gguf", "Qwen4-35B-A3B-Q4_K_M-00003-of-00003.gguf"],
            model.WeightShards.Select(shard => shard.RelativePath).ToArray());
        Assert.Equal("mtp-Qwen4-35B-A3B-Q4_0.gguf", model.Recipe.DraftWeights?.RelativePath);
        Assert.Equal("mmproj-Qwen4-35B-A3B-Q8_0.gguf", model.Recipe.VisionProjector?.RelativePath);
        Assert.True(model.SupportsVision);
        Assert.Equal(10_948_032 + 27_989_660_224 + 4_897_230_240 + 1_087_188_640 + 614_194_208,
            LocalModelCatalog.TotalDownloadSizeBytes(model));
    }

    [Fact]
    public void Qwen4_KeepsItsNGramTableOutOfGpuMemory()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;

        Assert.Equal(PerLayerEmbeddingBytes, model.Recipe.PerLayerEmbeddingBytes);
        Assert.Equal(LocalModelCatalog.TotalDownloadSizeBytes(model) - PerLayerEmbeddingBytes,
            LocalModelCatalog.GpuResidentSizeBytes(model));
    }

    // The cache floor holds the whole download. The runtime destination holds the runtime
    // and the compatibility copy of the first split, which is only metadata, so a shared
    // volume needs the cache floor plus that, not twice the cache floor.
    [Fact]
    public void Qwen4_ReservesDiskForTheDownloadAndCompatibilityCopy()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        var profile = new LocalManagedInferenceProfile(
            LlamaRuntimeCatalog.Find(System.Runtime.InteropServices.Architecture.X64, model.RuntimeFamily)!,
            model,
            LocalModelCatalog.GetProfiles(model)[0]);
        long download = LocalModelCatalog.TotalDownloadSizeBytes(model);

        Assert.True(model.MinimumFreeDiskBytes >= download);
        Assert.True(profile.MinimumRuntimeDiskBytes >= model.Weights.SizeBytes);
        Assert.True(profile.MinimumRuntimeDiskBytes <= 3L * 1024 * 1024 * 1024);
        Assert.Equal(model.MinimumFreeDiskBytes + profile.MinimumRuntimeDiskBytes,
            new LocalAiDiskSpaceInfo(0, 0, SharesVolume: true)
                .RequiredBytes(profile.MinimumRuntimeDiskBytes, model.MinimumFreeDiskBytes));
    }

    [Fact]
    public void Qwen4_OffersOnlyMeasuredContextTiers()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;

        Assert.Equal(
            ["ctx-262144-f16", "ctx-196608-f16", "ctx-131072-f16", "ctx-131072-q8_0", "ctx-65536-f16", "ctx-65536-q8_0"],
            LocalModelCatalog.GetProfiles(model).Select(profile => profile.Id).ToArray());
    }

    // Even the smallest profile needs more than a 24 GB card's whole memory, so 24 GB
    // GPUs default to Inkling 2 Mini (UD-Q4_K_XL).
    [Fact]
    public void Qwen4_DoesNotFitA24GbGpu()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;

        Assert.All(LocalModelCatalog.GetProfiles(model), profile =>
            Assert.True(LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile) > 24L * 1024 * 1024 * 1024));
    }

    // Peak GPU memory, in MiB, that llama-server b13171 used on an RTX PRO 6000 with the
    // ggml-org recipe, its Q4_0 MTP head, its vision projector and the app's preset
    // settings, filling each context to within 8,192 tokens after an image request.
    [Theory]
    [InlineData("ctx-262144-f16", 31_867)]
    [InlineData("ctx-196608-f16", 29_763)]
    [InlineData("ctx-131072-f16", 27_579)]
    [InlineData("ctx-131072-q8_0", 26_285)]
    [InlineData("ctx-65536-f16", 25_591)]
    [InlineData("ctx-65536-q8_0", 24_867)]
    public void Qwen4Profiles_KeepHalfAGibibyteAboveMeasuredPeaks(string profileId, long measuredMiB)
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        LocalInferenceRunProfile profile = LocalModelCatalog.FindProfile(model, profileId)!;

        Assert.True(LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile) >=
            (measuredMiB + 512) * 1024 * 1024);
    }

    // An RTX 5090 reports about 34.19 GB in total and 32.43 GB free when idle. It runs
    // NVIDIA's 196,608-token recipe, which fits that free memory. 262,144 tokens must not
    // fit its total, because its measured peak is above what the card has free.
    [Fact]
    public void Qwen4_A32GbCardRuns196KAndNever262K()
    {
        const long rtx5090TotalBytes = 34_190_458_880;
        const long rtx5090IdleFreeBytes = 32_432_455_680;
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        long Required(string profileId) => LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(
            model, LocalModelCatalog.FindProfile(model, profileId)!);

        Assert.True(Required("ctx-262144-f16") > rtx5090TotalBytes);
        Assert.True(Required("ctx-196608-f16") <= rtx5090IdleFreeBytes);
        Assert.True(model.Recipe.BackendSampling);
    }

    [Fact]
    public void Qwen4_UsesMeasuredSingleStreamMtpRecipe()
    {
        LocalModelRunRecipe recipe = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!.Recipe;

        Assert.Equal(SpeculativeDecodingMode.DraftMtp, recipe.SpeculativeDecoding);
        Assert.Equal(2, recipe.SpeculativeDraftMaxTokens);
        Assert.Equal(2_048, recipe.MicroBatchTokens);
        Assert.Equal(1, recipe.ParallelRequests);
        Assert.Equal(10, recipe.FullAttentionLayerCount);
        Assert.Equal(2, recipe.KeyValueHeadCount);
    }

    // NVIDIA's RTX Spark recipe states a minimum of 47.27 GiB. The Spark tier requires that
    // much, so a 48 GB Spark (48,585,498,624 bytes visible) cannot select it.
    [Fact]
    public void Qwen4RtxSparkProfile_RequiresNvidiasStatedMinimum()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        LocalInferenceRunProfile profile = Assert.Single(LocalModelCatalog.GetRtxSparkProfiles(model));

        Assert.Equal("ctx-763904-f16", profile.Id);
        Assert.Equal(KvCachePrecision.F16, profile.KeyCachePrecision);
        Assert.Equal(1_024, profile.BatchTokens);
        Assert.Equal(1_024, profile.MicroBatchTokens);
        long required = LocalInferenceEligibility.GetRequiredMemoryBytes(model, profile);
        long statedMinimum = (long)(47.27 * GiB);
        Assert.InRange(required, statedMinimum, statedMinimum + 64L * 1024 * 1024);
        Assert.True(required > 48_585_498_624);
    }

    // The Spark tier is resolved from a receipt but never offered by the generic fit-test,
    // so a discrete GPU of any size keeps the model's own tiers.
    [Fact]
    public void Qwen4RtxSparkProfile_IsFoundByReceiptButNotListedForDiscreteGpus()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;

        Assert.DoesNotContain(LocalModelCatalog.GetProfiles(model), profile => profile.BatchTokens is not null);
        Assert.NotNull(LocalModelCatalog.FindProfile(model, "ctx-763904-f16"));
        Assert.NotNull(LocalModelCatalog.FindProfile(model, LocalModelCatalog.Qwen4RtxSparkContextTokens,
            KvCachePrecision.F16, KvCachePrecision.F16, KvCachePrecision.F16, KvCachePrecision.F16));
        Assert.Empty(LocalModelCatalog.GetRtxSparkProfiles(LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_UnslothModelId)!));
    }

    // NVIDIA's Windows recipe for the RTX PRO 6000.
    [Fact]
    public void UnslothQwen4_PinsItsSplitsAndF16ProjectorWithTheEmbeddedMtpHead()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_UnslothModelId)!;
        LocalModelRunRecipe recipe = model.Recipe;

        Assert.Equal("UD-Q4_K_M/Qwen4-35B-A3B-UD-Q4_K_M-00001-of-00002.gguf", model.Weights.RelativePath);
        Assert.Equal(
            ["UD-Q4_K_M/Qwen4-35B-A3B-UD-Q4_K_M-00002-of-00002.gguf"],
            model.WeightShards.Select(shard => shard.RelativePath).ToArray());
        Assert.Null(recipe.DraftWeights);
        Assert.Equal("mmproj-F16.gguf", recipe.VisionProjector?.RelativePath);
        Assert.True(model.SupportsVision);
        Assert.Equal(23_664_328_800 + 11_520_258_240 + 899_283_200, LocalModelCatalog.TotalDownloadSizeBytes(model));
        Assert.True(model.MinimumFreeDiskBytes >= LocalModelCatalog.TotalDownloadSizeBytes(model));
        Assert.Equal(PerLayerEmbeddingBytes, recipe.PerLayerEmbeddingBytes);
        Assert.Equal(SpeculativeDecodingMode.DraftMtp, recipe.SpeculativeDecoding);
        Assert.Equal(3, recipe.SpeculativeDraftMaxTokens);
        Assert.Equal(4_096, recipe.BatchTokens);
        Assert.Equal(2_048, recipe.MicroBatchTokens);
        Assert.True(recipe.BackendSampling);
        Assert.False(model.IsDefault);
        Assert.Equal(LocalModelReasoningProfile.Qwen4, model.ReasoningProfile);
        Assert.Equal("ctx-1048576-f16", Assert.Single(LocalModelCatalog.GetProfiles(model)).Id);
    }

    // Peak GPU memory llama-server b13171 used on an RTX PRO 6000 with the unsloth recipe,
    // its F16 projector and the app's preset settings, measured like the ggml-org peaks.
    [Fact]
    public void UnslothQwen4Profile_KeepsHalfAGibibyteAboveItsMeasuredPeak()
    {
        const long measuredMiB = 59_970;
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_UnslothModelId)!;

        Assert.True(LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(
            model, LocalModelCatalog.GetProfiles(model)[0]) >= (measuredMiB + 512) * 1024 * 1024);
    }

    // The unsloth recipe is the default wherever its full context fits in GPU memory, on
    // either architecture. The first row is an RTX PRO 6000's reading, the third an RTX
    // 5090's, and the 59 GiB row sits just under the recipe's requirement.
    [Theory]
    [InlineData(RuntimeArchitecture.X64, 102_641_958_912, 101_000_000_000, LocalModelCatalog.Qwen4_35B_UnslothModelId, 1_048_576)]
    [InlineData(RuntimeArchitecture.X64, 51_527_024_640, 50_000_000_000, LocalModelCatalog.Qwen4_35BModelId, 262_144)]
    [InlineData(RuntimeArchitecture.X64, 34_190_458_880, 32_432_455_680, LocalModelCatalog.Qwen4_35BModelId, 196_608)]
    [InlineData(RuntimeArchitecture.X64, 63_350_767_616, 62_000_000_000, LocalModelCatalog.Qwen4_35BModelId, 262_144)]
    [InlineData(RuntimeArchitecture.X64, 85_899_345_920, 84_000_000_000, LocalModelCatalog.Qwen4_35B_UnslothModelId, 1_048_576)]
    [InlineData(RuntimeArchitecture.Arm64, 102_641_958_912, 101_000_000_000, LocalModelCatalog.Qwen4_35B_UnslothModelId, 1_048_576)]
    public void DefaultPick_UsesUnslothWhereItsFullContextFits(
        RuntimeArchitecture architecture, long totalBytes, long freeBytes, string expectedModelId, int expectedContextTokens)
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(architecture, totalBytes, freeBytes, new LocalAiDiskSpaceInfo(500 * GiB, 500 * GiB, SharesVolume: true)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(expectedModelId, result.Plan?.Model.Id);
        Assert.Equal(expectedContextTokens, result.Plan?.Profile.ContextTokens);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Default, result.Plan?.ModelSelectionOrigin);
    }

    // unsloth's first split holds real weights, so its compatibility copy is 23.7 GB and a
    // shared volume needs about 58 GiB. With less, the 96 GB card takes the ggml-org recipe.
    [Fact]
    public void DefaultPick_FallsBackToGgmlOrgWhenDiskCannotHoldUnsloth()
    {
        LocalInferenceEligibilityResult result = LocalInferenceEligibility.Evaluate(
            Host(RuntimeArchitecture.X64, 102_641_958_912, 101_000_000_000, new LocalAiDiskSpaceInfo(40 * GiB, 40 * GiB, SharesVolume: true)));

        Assert.Equal(LocalInferenceEligibilityStatus.Eligible, result.Status);
        Assert.Equal(LocalModelCatalog.Qwen4_35BModelId, result.Plan?.Model.Id);
    }

    // Pickers list the unsloth recipe only where it is the default, beside the ggml-org one.
    [Theory]
    [InlineData(102_641_958_912, true)]
    [InlineData(51_527_024_640, false)]
    [InlineData(34_190_458_880, false)]
    public void OfferedPlans_ListUnslothOnlyWhereItIsTheDefault(long totalBytes, bool listed)
    {
        HostHardwareInfo hardware = Host(RuntimeArchitecture.X64, totalBytes, totalBytes,
            new LocalAiDiskSpaceInfo(500 * GiB, 500 * GiB, SharesVolume: true));

        string[] offered = LocalInferenceEligibility
            .OfferedPlans(hardware, id => LocalInferenceEligibility.Evaluate(hardware, id))
            .Select(plan => plan.Model.Id)
            .ToArray();

        Assert.Equal(listed, offered.Contains(LocalModelCatalog.Qwen4_35B_UnslothModelId));
        Assert.Contains(LocalModelCatalog.Qwen4_35BModelId, offered);
    }

    private const long GiB = 1024L * 1024 * 1024;

    private static HostHardwareInfo Host(RuntimeArchitecture architecture, long totalBytes, long freeBytes, LocalAiDiskSpaceInfo disk) =>
        new(architecture, 64 * GiB, 48 * GiB,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA arbitrary adapter", totalBytes, freeBytes,
                DriverVersion: "616.30", CudaMajorVersion: 13, StableId: "GPU-capacity")],
            false, disk);

    [Fact]
    public void Qwen4Iq4Xs_PinsBothWeightSplitsAndTheVisionProjector()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_Iq4XsModelId)!;

        Assert.Equal("UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf", model.Weights.RelativePath);
        Assert.Equal(
            ["UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf"],
            model.WeightShards.Select(shard => shard.RelativePath).ToArray());
        // The MTP head is embedded in the first split.
        Assert.Null(model.Recipe.DraftWeights);
        Assert.Equal("mmproj-F16.gguf", model.Recipe.VisionProjector?.RelativePath);
        Assert.True(model.SupportsVision);
        Assert.Equal(LocalModelReasoningProfile.Qwen4, model.ReasoningProfile);
        Assert.Equal(20_516_282_464 + 11_520_258_240 + 899_283_200,
            LocalModelCatalog.TotalDownloadSizeBytes(model));
        Assert.True(model.MinimumFreeDiskBytes >= LocalModelCatalog.TotalDownloadSizeBytes(model));
    }

    [Fact]
    public void Qwen4Iq4Xs_KeepsItsNGramTableOutOfGpuMemory()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_Iq4XsModelId)!;

        Assert.Equal(PerLayerEmbeddingBytes, model.Recipe.PerLayerEmbeddingBytes);
        Assert.Equal(LocalModelCatalog.TotalDownloadSizeBytes(model) - PerLayerEmbeddingBytes,
            LocalModelCatalog.GpuResidentSizeBytes(model));
    }

    // NVIDIA's Windows recipe for 24 GB GeForce RTX GPUs.
    [Fact]
    public void Qwen4Iq4Xs_UsesThe24GbRecipe()
    {
        LocalModelRunRecipe recipe = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_Iq4XsModelId)!.Recipe;

        Assert.Equal(SpeculativeDecodingMode.DraftMtp, recipe.SpeculativeDecoding);
        Assert.Equal(3, recipe.SpeculativeDraftMaxTokens);
        Assert.Equal(1_024, recipe.BatchTokens);
        Assert.Equal(512, recipe.MicroBatchTokens);
        Assert.Equal(1, recipe.ParallelRequests);
        Assert.True(recipe.BackendSampling);
        Assert.Equal(10, recipe.FullAttentionLayerCount);
        Assert.Equal(2, recipe.KeyValueHeadCount);
    }

    // One tier, which fits a 24 GiB card's whole memory with Q8_0 KV.
    [Fact]
    public void Qwen4Iq4Xs_OffersOneTierThatFitsA24GbGpu()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_Iq4XsModelId)!;
        LocalInferenceRunProfile profile = Assert.Single(LocalModelCatalog.GetProfiles(model));

        Assert.Equal("ctx-93184-q8_0", profile.Id);
        Assert.Equal(LocalModelCatalog.Qwen4Iq4XsContextTokens, profile.ContextTokens);
        Assert.Equal(KvCachePrecision.Q8_0, profile.DraftKeyCachePrecision);
        Assert.True(LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile) < 24L * 1024 * 1024 * 1024);
    }

    // Peak GPU memory llama-server b13171 used on an idle RTX 3090 with the app's preset:
    // an 84,992-token prompt after a chat, a tool call and an image. The requirement stays
    // above that peak and within the memory that card reported free.
    [Fact]
    public void Qwen4Iq4Xs_RequirementSitsBetweenTheMeasuredPeakAndAnIdle24GbCard()
    {
        const long measuredPeakBytes = 22_800L * 1024 * 1024;
        const long idleRtx3090FreeBytes = 24_469_569_536;
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_Iq4XsModelId)!;
        long required = LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(
            model, LocalModelCatalog.GetProfiles(model)[0]);

        Assert.True(required >= measuredPeakBytes + 448L * 1024 * 1024);
        Assert.True(required <= idleRtx3090FreeBytes);
    }

    // An option only: never the catalog default and never a default-pick candidate.
    [Fact]
    public void Qwen4Iq4Xs_IsNeverADefault()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_Iq4XsModelId)!;

        Assert.False(model.IsDefault);
        Assert.True(model.IsExplicitAlternative);
        Assert.Equal(0, model.RecommendationPriority);
        Assert.Contains(model, LocalModelCatalog.Models);
    }

    // v2026.12.11 to v2026.12.14 installed Qwen4 with the Q8_0 MTP head. A receipt that names
    // that file keeps its exact pin; everything else about the recipe is the current one.
    [Fact]
    public void Qwen4ReceiptNamingTheEarlierDraftHead_ResolvesItsOwnPin()
    {
        LocalModelInfo current = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        string url = current.Weights.DownloadUri.AbsoluteUri;

        LocalModelInfo earlier = LocalModelCatalog.FindInstalled(
            current.Id, url, ["mtp-Qwen4-35B-A3B-Q8_0.gguf", "mmproj-Qwen4-35B-A3B-Q8_0.gguf"])!;

        Assert.Equal(current.Id, earlier.Id);
        Assert.Equal("mtp-Qwen4-35B-A3B-Q8_0.gguf", earlier.Recipe.DraftWeights!.RelativePath);
        Assert.Equal(2_006_806_176, earlier.Recipe.DraftWeights.SizeBytes);
        Assert.Equal(
            "26cf4dec3de9cbca3ed3f5a72278b091f86ab90320d4eaffc2b1557b744f7eb2",
            earlier.Recipe.DraftWeights.Sha256.Value);
        Assert.Equal(current.Weights, earlier.Weights);
        Assert.Equal(current.WeightShards.AsEnumerable(), earlier.WeightShards.AsEnumerable());
        Assert.Equal(current.Recipe.VisionProjector, earlier.Recipe.VisionProjector);
        Assert.Same(LocalModelCatalog.GetProfiles(current), LocalModelCatalog.GetProfiles(earlier));

        // A receipt with the current head, and every fresh lookup, gets the current recipe.
        Assert.Same(current, LocalModelCatalog.FindInstalled(
            current.Id, url, ["mtp-Qwen4-35B-A3B-Q4_0.gguf", "mmproj-Qwen4-35B-A3B-Q8_0.gguf"]));
        Assert.Same(current, LocalModelCatalog.FindInstalled(current.Id));
        Assert.DoesNotContain(LocalModelCatalog.Models, model => ReferenceEquals(model, earlier));
        // Another model listing the same file name is not Qwen4.
        Assert.Same(
            LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35B_UnslothModelId),
            LocalModelCatalog.FindInstalled(
                LocalModelCatalog.Qwen4_35B_UnslothModelId, url, ["mtp-Qwen4-35B-A3B-Q8_0.gguf"]));
    }
}
