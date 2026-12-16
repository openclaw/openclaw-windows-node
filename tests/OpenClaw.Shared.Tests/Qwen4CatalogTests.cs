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
        Assert.Equal("mtp-Qwen4-35B-A3B-Q8_0.gguf", model.Recipe.DraftWeights?.RelativePath);
        Assert.Equal("mmproj-Qwen4-35B-A3B-Q8_0.gguf", model.Recipe.VisionProjector?.RelativePath);
        Assert.True(model.SupportsVision);
        Assert.Equal(10_948_032 + 27_989_660_224 + 4_897_230_240 + 2_006_806_176 + 614_194_208,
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
            ["ctx-262144-f16", "ctx-131072-f16", "ctx-131072-q8_0", "ctx-65536-f16", "ctx-65536-q8_0"],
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

    // Peak GPU memory llama-server b13075 used on an RTX PRO 6000 with the ggml-org
    // recipe, its vision projector and the app's preset settings, filling each context
    // to within 8,192 tokens and then answering an image request.
    [Theory]
    [InlineData("ctx-262144-f16", 36_181_114_880)]
    [InlineData("ctx-131072-f16", 30_548_164_608)]
    [InlineData("ctx-131072-q8_0", 29_453_451_264)]
    [InlineData("ctx-65536-f16", 27_721_203_712)]
    [InlineData("ctx-65536-q8_0", 27_236_761_600)]
    public void Qwen4Profiles_KeepHalfAGibibyteAboveMeasuredPeaks(string profileId, long measuredBytes)
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        LocalInferenceRunProfile profile = LocalModelCatalog.FindProfile(model, profileId)!;

        Assert.True(LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile) >=
            measuredBytes + 512L * 1024 * 1024);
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
}
