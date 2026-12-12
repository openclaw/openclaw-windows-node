using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.Shared.Tests;

public class LocalModelDraftCapacityTests
{
    [Theory]
    [InlineData(KvCachePrecision.F16, 671_088_640)]
    [InlineData(KvCachePrecision.Q8_0, 356_515_840)]
    public void DraftCache_AccountsForEveryAttentionLayer(KvCachePrecision precision, long expectedBytes)
    {
        LocalModelRunRecipe recipe = Recipe(draftAttentionLayerCount: 5);
        var profile = new LocalInferenceRunProfile("draft-capacity", 131_072,
            KvCachePrecision.Q8_0, KvCachePrecision.Q8_0, precision, precision, 1);

        Assert.Equal(expectedBytes, LocalInferenceQualificationPolicy.GetDraftKvCacheMemoryBytes(recipe, profile));
    }

    [Fact]
    public void ExistingRecipes_RetainSingleLayerDraftCapacity()
    {
        string[] existingModels = [LocalModelCatalog.Qwen38_27BModelId, LocalModelCatalog.Qwen35BModelId,
            LocalModelCatalog.Qwen27BModelId, LocalModelCatalog.Qwen38_27B_DFlashModelId];
        Assert.All(existingModels, id => Assert.Equal(1, LocalModelCatalog.Find(id)!.Recipe.DraftAttentionLayerCount));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Recipe_RejectsInvalidDraftLayerCount(int count)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Recipe(count));
    }

    [Fact]
    public void Recipe_AcceptsSeparatelyPinnedMtpHead()
    {
        LocalModelRunRecipe recipe = Recipe(1, SpeculativeDecodingMode.DraftMtp);

        Assert.NotNull(recipe.DraftWeights);
    }

    [Fact]
    public void Recipe_RejectsDraftCheckpointWithoutSpeculativeDecoding()
    {
        Assert.Throws<ArgumentException>(() => Recipe(1, SpeculativeDecodingMode.None));
    }

    [Fact]
    public void OnDemandPerLayerEmbeddings_StayOutOfGpuMemoryButNotTheDownload()
    {
        LocalModelInfo original = LocalModelCatalog.Find(LocalModelCatalog.Qwen35BModelId)!;
        LocalModelInfo model = original with { Recipe = OnDemand(original.Recipe, 4_000_000_000) };
        LocalInferenceRunProfile profile = LocalModelCatalog.GetProfiles(original)[0];

        Assert.Equal(LocalModelCatalog.TotalDownloadSizeBytes(original), LocalModelCatalog.TotalDownloadSizeBytes(model));
        Assert.Equal(LocalModelCatalog.TotalDownloadSizeBytes(model) - 4_000_000_000, LocalModelCatalog.GpuResidentSizeBytes(model));
        Assert.Equal(
            LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(original, profile) - 4_000_000_000,
            LocalInferenceQualificationPolicy.GetRequiredMemoryBytes(model, profile));
    }

    [Fact]
    public void Recipe_RejectsNegativePerLayerEmbeddingBytes()
    {
        LocalModelRunRecipe recipe = LocalModelCatalog.Find(LocalModelCatalog.Qwen35BModelId)!.Recipe;
        Assert.Throws<ArgumentOutOfRangeException>(() => OnDemand(recipe, -1));
    }

    internal static LocalModelRunRecipe OnDemand(LocalModelRunRecipe original, long perLayerEmbeddingBytes) =>
        new(original.BatchTokens, original.MicroBatchTokens, original.ParallelRequests,
            original.FullAttentionLayerCount, original.KeyValueHeadCount, original.KeyValueHeadDimension,
            original.FlashAttention, original.OffloadAllLayers, original.SpeculativeDecoding,
            original.SpeculativeDraftMaxTokens, original.Sampling, original.DraftWeights,
            perLayerEmbeddingBytes: perLayerEmbeddingBytes);

    private static LocalModelRunRecipe Recipe(
        int draftAttentionLayerCount,
        SpeculativeDecodingMode mode = SpeculativeDecodingMode.DraftDFlash) => new(
        batchTokens: 2048,
        microBatchTokens: 512,
        parallelRequests: 1,
        fullAttentionLayerCount: 8,
        keyValueHeadCount: 2,
        keyValueHeadDimension: 128,
        flashAttention: true,
        offloadAllLayers: true,
        speculativeDecoding: mode,
        speculativeDraftMaxTokens: 7,
        sampling: new ModelSamplingPreset(1, 40, .95, .05, 1, 0),
        draftWeights: LocalModelCatalog.Find(LocalModelCatalog.Qwen38_27B_DFlashModelId)!.Recipe.DraftWeights,
        draftAttentionLayerCount: draftAttentionLayerCount);
}
