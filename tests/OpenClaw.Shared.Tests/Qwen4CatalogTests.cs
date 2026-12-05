using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.Shared.Tests;

public class Qwen4CatalogTests
{
    private const long PerLayerEmbeddingBytes = 11_520_258_048;

    [Fact]
    public void Qwen4_PinsBothWeightSplitsAndTheSeparateMtpHead()
    {
        LocalModelInfo model = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;

        Assert.Equal("UD-Q4_K_S/Qwen4-35B-A3B-UD-Q4_K_S-00001-of-00002.gguf", model.Weights.RelativePath);
        Assert.Equal("UD-Q4_K_S/Qwen4-35B-A3B-UD-Q4_K_S-00002-of-00002.gguf",
            Assert.Single(model.WeightShards).RelativePath);
        Assert.Equal("MTP/mtp-Qwen4-35B-A3B-Q8_0.gguf", model.Recipe.DraftWeights?.RelativePath);
        Assert.Equal(22_655_508_576 + 11_520_258_240 + 2_006_805_984, LocalModelCatalog.TotalDownloadSizeBytes(model));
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

    // Peak GPU memory llama-server used on an RTX 5090 with the recipe, filling each
    // context to within 8,192 tokens.
    [Theory]
    [InlineData("ctx-131072-f16", 29_770_121_216)]
    [InlineData("ctx-131072-q8_0", 28_622_979_072)]
    [InlineData("ctx-65536-f16", 27_423_408_128)]
    public void Qwen4Profiles_KeepHalfAGibibyteAboveMeasuredRtx5090Peaks(string profileId, long measuredBytes)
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
