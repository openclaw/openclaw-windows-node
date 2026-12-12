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

    // The disk floor applies to each destination, and twice over when the Hugging Face
    // cache and the runtime share a volume. It must hold the whole download in the cache,
    // and with the compatibility copy of the first split when they share a volume.
    [Fact]
    public void Qwen4_ReservesDiskForTheDownloadAndCompatibilityCopy()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        long download = LocalModelCatalog.TotalDownloadSizeBytes(model);

        Assert.True(model.MinimumFreeDiskBytes >= download);
        Assert.True(new LocalAiDiskSpaceInfo(0, 0, SharesVolume: true).RequiredBytes(model.MinimumFreeDiskBytes) >=
            download + model.Weights.SizeBytes);
    }

    [Fact]
    public void Qwen4_OffersOnlyMeasuredContextTiers()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;

        Assert.Equal(
            ["ctx-262144-f16", "ctx-131072-f16", "ctx-131072-q8_0", "ctx-65536-f16", "ctx-65536-q8_0"],
            LocalModelCatalog.GetProfiles(model).Select(profile => profile.Id).ToArray());
    }

    // Peak GPU memory llama-server b13001 used on an RTX PRO 6000 with the ggml-org
    // recipe and the app's preset settings, filling each context to within 8,192 tokens.
    [Theory]
    [InlineData("ctx-262144-f16", 32_982_958_080)]
    [InlineData("ctx-131072-f16", 28_279_046_144)]
    [InlineData("ctx-131072-q8_0", 27_134_001_152)]
    [InlineData("ctx-65536-f16", 25_934_430_208)]
    [InlineData("ctx-65536-q8_0", 25_393_364_992)]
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
        Assert.Equal(1_024, recipe.MicroBatchTokens);
        Assert.Equal(1, recipe.ParallelRequests);
        Assert.Equal(10, recipe.FullAttentionLayerCount);
        Assert.Equal(2, recipe.KeyValueHeadCount);
    }
}
