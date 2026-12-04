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
