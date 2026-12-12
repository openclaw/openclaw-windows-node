using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// The optional launch-recipe fields (backend sampling, image token limit): constructor
/// validation, and which catalog models set them, so no other model's preset changes.
/// </summary>
public class LocalModelRecipeOptionTests
{
    private static PinnedArtifact Projector =>
        LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniIq3XxsModelId)!.Recipe.VisionProjector!;

    [Fact]
    public void OptionalFields_DefaultToOff()
    {
        LocalModelRunRecipe recipe = Recipe();

        Assert.False(recipe.BackendSampling);
        Assert.Null(recipe.ImageMaxTokens);
    }

    [Fact]
    public void OptionalFields_AreKeptAsGiven()
    {
        LocalModelRunRecipe recipe = Recipe(visionProjector: Projector, backendSampling: true, imageMaxTokens: 256);

        Assert.True(recipe.BackendSampling);
        Assert.Equal(256, recipe.ImageMaxTokens);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ImageMaxTokens_MustBePositive(int imageMaxTokens)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            () => Recipe(visionProjector: Projector, imageMaxTokens: imageMaxTokens));
        Assert.Equal("imageMaxTokens", error.ParamName);
    }

    [Fact]
    public void ImageMaxTokens_RequiresAVisionProjector()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Recipe(imageMaxTokens: 256));
        Assert.Equal("imageMaxTokens", error.ParamName);
    }

    [Fact]
    public void OnlyInkling2Mini_SamplesInTheBackend()
    {
        Assert.Equal(
            new[] { LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalModelCatalog.Inkling2MiniQ4KXlModelId },
            LocalModelCatalog.Models.Where(model => model.Recipe.BackendSampling).Select(model => model.Id));
    }

    [Fact]
    public void OnlyInkling2MiniIq3Xxs_LimitsImageTokens()
    {
        LocalModelInfo model = Assert.Single(LocalModelCatalog.Models, model => model.Recipe.ImageMaxTokens is not null);
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, model.Id);
    }

    private static LocalModelRunRecipe Recipe(
        PinnedArtifact? visionProjector = null,
        bool backendSampling = false,
        int? imageMaxTokens = null) => new(
        batchTokens: 2048,
        microBatchTokens: 512,
        parallelRequests: 1,
        fullAttentionLayerCount: 8,
        keyValueHeadCount: 2,
        keyValueHeadDimension: 128,
        flashAttention: true,
        offloadAllLayers: true,
        speculativeDecoding: SpeculativeDecodingMode.DraftMtp,
        speculativeDraftMaxTokens: 2,
        sampling: new ModelSamplingPreset(1, 20, .95, 0, 1, 0),
        visionProjector: visionProjector,
        backendSampling: backendSampling,
        imageMaxTokens: imageMaxTokens);
}
