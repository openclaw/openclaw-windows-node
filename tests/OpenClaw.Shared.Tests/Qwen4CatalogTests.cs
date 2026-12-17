using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;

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
}
