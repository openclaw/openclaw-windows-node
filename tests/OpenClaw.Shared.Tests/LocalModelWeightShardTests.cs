using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.Shared.Tests;

public class LocalModelWeightShardTests
{
    [Fact]
    public void AdditionalArtifacts_PlaceWeightShardsBetweenDraftAndProjector()
    {
        LocalModelInfo bolt = LocalModelCatalog.Find(LocalModelCatalog.NemotronBoltModelId)!;
        PinnedArtifact shard = Shard(bolt.Weights);
        LocalModelInfo model = bolt with { WeightShards = [shard] };

        Assert.Equal(
            [bolt.Recipe.DraftWeights!, shard, bolt.Recipe.VisionProjector!],
            LocalModelCatalog.AdditionalArtifacts(model).ToArray());
        Assert.Equal(
            LocalModelCatalog.TotalDownloadSizeBytes(bolt) + shard.SizeBytes,
            LocalModelCatalog.TotalDownloadSizeBytes(model));
    }

    [Fact]
    public void CatalogShards_ShareTheirPrimarySourceAndDirectory()
    {
        foreach (LocalModelInfo model in LocalModelCatalog.Models.Where(model => !model.WeightShards.IsEmpty))
        {
            string directory = Path.GetDirectoryName(model.Weights.RelativePath) ?? "";
            int count = model.WeightShards.Length + 1;
            Assert.EndsWith($"-00001-of-{count:D5}.gguf", model.Weights.RelativePath);
            for (int index = 0; index < model.WeightShards.Length; index++)
            {
                PinnedArtifact shard = model.WeightShards[index];
                Assert.Equal(ArtifactRole.ModelWeights, shard.Role);
                Assert.Equal(model.Weights.Source, shard.Source);
                Assert.Equal(directory, Path.GetDirectoryName(shard.RelativePath) ?? "");
                Assert.EndsWith($"-{index + 2:D5}-of-{count:D5}.gguf", shard.RelativePath);
            }
        }
    }

    private static PinnedArtifact Shard(PinnedArtifact primary) =>
        new("test-shard", ArtifactRole.ModelWeights, primary.Source, "model-00002-of-00002.gguf",
            1_000, new Sha256Digest(new string('a', 64)));
}
