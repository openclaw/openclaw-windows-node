using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.Shared.Tests;

/// <summary>Pins the two Inkling 2 Mini catalog entries: artifacts, recipe and profiles.</summary>
public class Inkling2CatalogTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private const string UnslothRepo = "unsloth/Inkling-2-Mini-GGUF";
    private const string UnslothRevision = "8078d149286eec7193795413b9e0643da6d11fa1";
    private const string GgmlOrgRepo = "ggml-org/Inkling-2-Mini-GGUF";
    private const string GgmlOrgRevision = "0bdc580634ceac4c4d921f452777bf44228de9af";

    private static LocalModelInfo Iq3 => LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniIq3XxsModelId)!;
    private static LocalModelInfo Q4 => LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniQ4KXlModelId)!;

    [Fact]
    public void Ids_AreTheStableReceiptIdentifiers()
    {
        Assert.Equal("inkling-2-mini-ud-iq3-xxs", LocalModelCatalog.Inkling2MiniIq3XxsModelId);
        Assert.Equal("inkling-2-mini-ud-q4-k-xl", LocalModelCatalog.Inkling2MiniQ4KXlModelId);
    }

    [Fact]
    public void Iq3Xxs_PinsWeightsAndTheQ8VisionProjector()
    {
        LocalModelInfo model = Assert.IsType<LocalModelInfo>(LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniIq3XxsModelId));

        Assert.Equal("Inkling 2 Mini (UD-IQ3_XXS)", model.DisplayName);
        Assert.Equal("UD-IQ3_XXS", model.Quantization);
        AssertArtifact(model.Weights, LocalModelCatalog.Inkling2MiniIq3XxsModelId, UnslothRepo, UnslothRevision,
            "Inkling-2-Mini-UD-IQ3_XXS.gguf", 11_663_310_784,
            "fd9ccedae17c1bb89744612fbb46730b5275f2a342133d0419776bd1ae311657");
        Assert.Equal(ArtifactRole.ModelWeights, model.Weights.Role);
        PinnedArtifact projector = Assert.IsType<PinnedArtifact>(model.Recipe.VisionProjector);
        AssertArtifact(projector, "inkling-2-mini-vision-projector-q8-0", GgmlOrgRepo, GgmlOrgRevision,
            "mmproj-Inkling-2-Mini-Q8_0.gguf", 345_910_944,
            "233287272ec5ac39b4168677aba54a4c024f202410f5629fac1830e1059f8abb");
        Assert.Equal(new[] { projector }, LocalModelCatalog.AdditionalArtifacts(model));
        Assert.Equal(11_663_310_784 + 345_910_944, LocalModelCatalog.TotalDownloadSizeBytes(model));
        Assert.Equal(
            $"https://huggingface.co/{UnslothRepo}/resolve/{UnslothRevision}/Inkling-2-Mini-UD-IQ3_XXS.gguf?download=true",
            model.Weights.DownloadUri.AbsoluteUri);
        Assert.Equal(
            $"https://huggingface.co/{GgmlOrgRepo}/resolve/{GgmlOrgRevision}/mmproj-Inkling-2-Mini-Q8_0.gguf?download=true",
            projector.DownloadUri.AbsoluteUri);
    }

    [Fact]
    public void Q4KXl_PinsWeightsAndTheBf16VisionProjector()
    {
        LocalModelInfo model = Assert.IsType<LocalModelInfo>(LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniQ4KXlModelId));

        Assert.Equal("Inkling 2 Mini (UD-Q4_K_XL)", model.DisplayName);
        Assert.Equal("UD-Q4_K_XL", model.Quantization);
        AssertArtifact(model.Weights, LocalModelCatalog.Inkling2MiniQ4KXlModelId, UnslothRepo, UnslothRevision,
            "Inkling-2-Mini-UD-Q4_K_XL.gguf", 17_629_760_736,
            "e64276656f072e9b2197a61723667cbdb71da66a716ffd966e572c21088f3cd3");
        Assert.Equal(ArtifactRole.ModelWeights, model.Weights.Role);
        PinnedArtifact projector = Assert.IsType<PinnedArtifact>(model.Recipe.VisionProjector);
        AssertArtifact(projector, "inkling-2-mini-vision-projector-bf16", UnslothRepo, UnslothRevision,
            "mmproj-BF16.gguf", 641_805_760,
            "2c165c78790e78a3f45a2d1e9e931083e52ee69d45ff2a0dc9c281fdf1a666e7");
        Assert.Equal(new[] { projector }, LocalModelCatalog.AdditionalArtifacts(model));
        Assert.Equal(17_629_760_736 + 641_805_760, LocalModelCatalog.TotalDownloadSizeBytes(model));
        Assert.Equal(
            $"https://huggingface.co/{UnslothRepo}/resolve/{UnslothRevision}/Inkling-2-Mini-UD-Q4_K_XL.gguf?download=true",
            model.Weights.DownloadUri.AbsoluteUri);
        Assert.Equal(
            $"https://huggingface.co/{UnslothRepo}/resolve/{UnslothRevision}/mmproj-BF16.gguf?download=true",
            projector.DownloadUri.AbsoluteUri);
    }

    [Theory]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId, 512, 256, 256)]
    [InlineData(LocalModelCatalog.Inkling2MiniQ4KXlModelId, 256, 256, null)]
    public void BothQuantizations_UseTheRecipeLaunchSettings(
        string modelId, int batch, int microBatch, int? imageMaxTokens)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)!;
        LocalModelRunRecipe recipe = model.Recipe;

        Assert.Equal((batch, microBatch, 1), (recipe.BatchTokens, recipe.MicroBatchTokens, recipe.ParallelRequests));
        Assert.Equal((8, 8, 128), (recipe.FullAttentionLayerCount, recipe.KeyValueHeadCount, recipe.KeyValueHeadDimension));
        Assert.True(recipe.FlashAttention);
        Assert.True(recipe.OffloadAllLayers);
        Assert.Equal(SpeculativeDecodingMode.None, recipe.SpeculativeDecoding);
        Assert.Equal(0, recipe.SpeculativeDraftMaxTokens);
        Assert.Null(recipe.DraftWeights);
        Assert.Equal(new ModelSamplingPreset(1.0, 0, 1.0, 0.0, 1.0, 0.0), recipe.Sampling);
        // Zero disables the prompt cache; null would keep the runtime default. One context
        // checkpoint is the 16 GB recipe's value, applied to both quantizations.
        Assert.Equal(0, recipe.PromptCacheMiB);
        Assert.Equal(1, recipe.MaximumContextCheckpoints);
        Assert.True(recipe.BackendSampling);
        Assert.Equal(imageMaxTokens, recipe.ImageMaxTokens);
        Assert.NotNull(recipe.VisionProjector);
        Assert.True(model.SupportsVision);
        Assert.False(model.IsDefault);
        Assert.True(model.IsExplicitAlternative);
        // The same llama.cpp runtime as every other standard catalog model.
        Assert.Equal(LlamaRuntimeCatalog.Find(System.Runtime.InteropServices.Architecture.X64)!.Family, model.RuntimeFamily);
        Assert.Equal(LocalModelReasoningProfile.Qwen38, model.ReasoningProfile);
        Assert.Equal(0, model.MinimumSystemMemoryBytes);
        // Per destination: the weights and projector rounded up to whole GiB.
        long download = LocalModelCatalog.TotalDownloadSizeBytes(model);
        Assert.InRange(model.MinimumFreeDiskBytes, download, download + GiB);
        Assert.Equal(0, model.MinimumFreeDiskBytes % GiB);
    }

    [Fact]
    public void RecommendationPriorities_PlaceIq3BetweenBonsaiAndQwen27BAndQ4BetweenQwen38AndQwen4()
    {
        Assert.Equal(150, Iq3.RecommendationPriority);
        Assert.True(LocalModelCatalog.Find(LocalModelCatalog.Bonsai2ModelId)!.RecommendationPriority < Iq3.RecommendationPriority);
        Assert.True(Iq3.RecommendationPriority < LocalModelCatalog.Find(LocalModelCatalog.Qwen27BModelId)!.RecommendationPriority);
        // Q4_K_XL wins over Qwen3.8 27B where Qwen4 does not fit, and gives way to Qwen4 where it does.
        Assert.Equal(450, Q4.RecommendationPriority);
        Assert.True(LocalModelCatalog.Find(LocalModelCatalog.Qwen38_27BModelId)!.RecommendationPriority < Q4.RecommendationPriority);
        Assert.True(Q4.RecommendationPriority < LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!.RecommendationPriority);
    }

    [Theory]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId)]
    [InlineData(LocalModelCatalog.Inkling2MiniQ4KXlModelId)]
    public void BothQuantizations_OfferTheRecipeProfileThenTheReducedFallback(string modelId)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)!;
        IReadOnlyList<LocalInferenceRunProfile> profiles = LocalModelCatalog.GetProfiles(model);

        Assert.Equal(new[] { "ctx-131072-q8_0", "ctx-65536-q8_0" }, profiles.Select(p => p.Id));
        Assert.Equal(new[] { 131_072, 65_536 }, profiles.Select(p => p.ContextTokens));
        Assert.Equal(new[] { 3L * 1024 * 1024 * 1024, 2L * 1024 * 1024 * 1024 }, profiles.Select(p => p.RuntimeWorkspaceBytes));
        foreach (LocalInferenceRunProfile profile in profiles)
        {
            Assert.Equal(KvCachePrecision.Q8_0, profile.KeyCachePrecision);
            Assert.Equal(KvCachePrecision.Q8_0, profile.ValueCachePrecision);
            Assert.Equal(KvCachePrecision.Q8_0, profile.DraftKeyCachePrecision);
            Assert.Equal(KvCachePrecision.Q8_0, profile.DraftValueCachePrecision);
            Assert.Same(profile, LocalModelCatalog.FindProfile(model, profile.Id));
        }
    }

    [Theory]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId)]
    [InlineData(LocalModelCatalog.Inkling2MiniQ4KXlModelId)]
    public void RequiredMemory_IsDownloadPlusQ8KvCachePlusWorkspace(string modelId)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)!;
        // 8 full-attention layers x 8 KV heads, K and V, 128 dims as Q8_0 (4 blocks of 34 bytes).
        const long kvBytesPerToken = 8L * 8 * 2 * (4 * 34);

        foreach (LocalInferenceRunProfile profile in LocalModelCatalog.GetProfiles(model))
        {
            Assert.Equal(
                LocalModelCatalog.TotalDownloadSizeBytes(model) + kvBytesPerToken * profile.ContextTokens +
                profile.RuntimeWorkspaceBytes,
                LocalInferenceEligibility.GetRequiredMemoryBytes(model, profile));
        }
    }

    [Theory]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId)]
    [InlineData(LocalModelCatalog.Inkling2MiniQ4KXlModelId)]
    public void BothQuantizations_AreCurrentCatalogModelsResolvedFromReceipts(string modelId)
    {
        LocalModelInfo model = Assert.IsType<LocalModelInfo>(LocalModelCatalog.Find(modelId));

        Assert.Contains(model, LocalModelCatalog.Models);
        Assert.Contains(model, LocalModelCatalog.ExplicitAlternatives);
        Assert.Same(model, LocalModelCatalog.Find(modelId.ToUpperInvariant()));
        Assert.Same(model, LocalModelCatalog.FindInstalled(modelId));
        Assert.Same(model, LocalModelCatalog.FindInstalled(modelId, "https://example.invalid/model.gguf"));
        Assert.False(LocalModelCatalog.IsLegacy(modelId));
        // The selected profile re-derives deterministically, so receipts are re-selected.
        Assert.False(LocalModelCatalog.RequiresRecordedProfile(modelId));
        Assert.NotSame(model, LocalModelCatalog.Default);
    }

    private static void AssertArtifact(
        PinnedArtifact artifact,
        string id,
        string repo,
        string revision,
        string file,
        long bytes,
        string sha)
    {
        Assert.Equal(id, artifact.Id);
        Assert.Equal(repo, artifact.Source.RepositoryId);
        Assert.Equal(revision, artifact.Source.ImmutableRevision);
        Assert.Equal(file, artifact.RelativePath);
        Assert.Equal(bytes, artifact.SizeBytes);
        Assert.Equal(sha, artifact.Sha256.Value);
        Assert.Same(LocalInferenceCatalogProvenance.NvidiaCair, artifact.CatalogProvenance);
    }
}
