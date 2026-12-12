using OpenClaw.Shared.Inference.Catalog;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// Pins the CUDA 13.5 llama.cpp runtime family that Inkling 2 Mini runs on.
/// </summary>
public class LlamaRuntimeCuda135Tests
{
    private const string Family = LlamaRuntimeCatalog.Cuda135RuntimeFamily;
    private const string ReleaseCommit = "c0bdc415ba4e845d6d26dc952148a2be50bd4201";

    [Theory]
    [InlineData(RuntimeArchitecture.X64, LlamaRuntimeCatalog.Cuda135X64RuntimeId, "b13075-cuda13.5-x64")]
    [InlineData(RuntimeArchitecture.Arm64, LlamaRuntimeCatalog.Cuda135Arm64RuntimeId, "b13075-cuda13.5-arm64")]
    public void Find_ReturnsTheCuda135RuntimeForEachSupportedArchitecture(
        RuntimeArchitecture architecture,
        string expectedId,
        string literalId)
    {
        LlamaRuntimeVariant runtime = Assert.IsType<LlamaRuntimeVariant>(LlamaRuntimeCatalog.Find(architecture, Family));

        Assert.Equal(literalId, expectedId);
        Assert.Equal(expectedId, runtime.Id);
        Assert.Equal(architecture, runtime.Architecture);
        Assert.Equal("llama.cpp-cuda13.5", runtime.Family);
        Assert.Equal("b13075", runtime.ReleaseTag);
        Assert.Equal(new Version(13, 5), runtime.CudaVersion);
        Assert.Same(runtime, LlamaRuntimeCatalog.FindInstalled(runtime.Id));
        Assert.DoesNotContain(runtime, LlamaRuntimeCatalog.Variants);
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X86)]
    [InlineData(RuntimeArchitecture.Arm)]
    public void Find_HasNoCuda135RuntimeForAnUnsupportedArchitecture(RuntimeArchitecture architecture)
    {
        Assert.Null(LlamaRuntimeCatalog.Find(architecture, Family));
    }

    [Fact]
    public void FindInstalled_RejectsANearMissCuda135RuntimeId()
    {
        Assert.Null(LlamaRuntimeCatalog.FindInstalled("b13075-cuda13.5-X64"));
        Assert.Null(LlamaRuntimeCatalog.FindInstalled("b13075-cuda13.4-x64"));
    }

    // The b12957 runtime ids this family first used were never released, so no receipt
    // names them and the catalog keeps no legacy entry for them.
    [Theory]
    [InlineData("inkling2-b12957-cuda13.5-x64")]
    [InlineData("inkling2-b12957-cuda13.5-arm64")]
    public void FindInstalled_DoesNotResolveTheUnreleasedB12957RuntimeIds(string id)
    {
        Assert.Null(LlamaRuntimeCatalog.FindInstalled(id));
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X64,
        "llama-b13075-bin-win-cuda-13.5-x64.zip", 235_323_749L,
        "febb7f6384b2a13353f832e218e303d3152bce8e986b44520f29bdb3b2333dd4",
        "cudart-llama-bin-win-cuda-13.5-x64.zip", 426_314_199L,
        "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba")]
    [InlineData(RuntimeArchitecture.Arm64,
        "llama-b13075-bin-win-cuda-13.5-arm64.zip", 222_445_442L,
        "ea81b2be0c7b6be645c450c0d445c99acb604281fa36af575f4fba4c25a686ca",
        "cudart-llama-bin-win-cuda-13.5-arm64.zip", 278_821_062L,
        "f89e7b2457f627d052dd99f42205ddfd01964454809754cdc649cffc74320dca")]
    public void Artifacts_ArePinnedToTheB13075Release(
        RuntimeArchitecture architecture,
        string binaryFile,
        long binarySize,
        string binarySha,
        string cudartFile,
        long cudartSize,
        string cudartSha)
    {
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.Find(architecture, Family)!;

        Assert.Equal(2, runtime.Artifacts.Count);
        PinnedArtifact binary = Assert.Single(runtime.Artifacts, a => a.Role == ArtifactRole.RuntimeBinary);
        PinnedArtifact cudart = Assert.Single(runtime.Artifacts, a => a.Role == ArtifactRole.RuntimeDependency);
        AssertReleaseArtifact(binary, binaryFile, binarySize, binarySha);
        AssertReleaseArtifact(cudart, cudartFile, cudartSize, cudartSha);
        Assert.Equal(binarySize + cudartSize, runtime.TotalDownloadSizeBytes);
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X64)]
    [InlineData(RuntimeArchitecture.Arm64)]
    public void RequiredFiles_PinTheServerAndCudaLibrariesItLoads(RuntimeArchitecture architecture)
    {
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.Find(architecture, Family)!;
        string[] names = runtime.RequiredFiles.Select(file => file.FileName).ToArray();

        Assert.NotEmpty(names);
        Assert.Equal(names.Length, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (string required in new[]
                 {
                     LlamaRuntimeCatalog.ServerExecutableName,
                     LlamaRuntimeCatalog.ServerImplementationLibraryName,
                     "mtmd.dll",
                     "ggml-cuda.dll",
                     "cublas64_13.dll",
                 })
        {
            Assert.Contains(required, names);
        }

        Assert.All(runtime.RequiredFiles, file => Assert.True(file.SizeBytes > 0, file.FileName));
    }

    [Fact]
    public void ExistingRuntimes_AreUnchanged()
    {
        Assert.Equal(LlamaRuntimeCatalog.X64RuntimeId, LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64)!.Id);
        Assert.Equal(LlamaRuntimeCatalog.Arm64RuntimeId, LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64)!.Id);
        Assert.Same(LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64),
            LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64, "llama.cpp"));
        Assert.Same(BonsaiRuntimeCatalog.X64,
            LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64, BonsaiRuntimeCatalog.Family));
        Assert.Equal(LlamaRuntimeCatalog.NemotronBoltArm64RuntimeId,
            LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64, LlamaRuntimeCatalog.NemotronBoltRuntimeFamily)!.Id);

        LlamaRuntimeVariant[] existing =
        [
            .. LlamaRuntimeCatalog.Variants,
            BonsaiRuntimeCatalog.X64,
            LlamaRuntimeCatalog.FindInstalled(LlamaRuntimeCatalog.NemotronBoltArm64RuntimeId)!,
            LlamaRuntimeCatalog.FindInstalled("b10655-cuda13-x64")!,
            LlamaRuntimeCatalog.FindInstalled("b11026-cuda13-arm64")!,
        ];
        Assert.All(existing, runtime => Assert.NotEqual(Family, runtime.Family));
        Assert.All(LlamaRuntimeCatalog.Variants, runtime => Assert.Equal(LlamaRuntimeCatalog.ReleaseTag, runtime.ReleaseTag));
    }

    [Fact]
    public void CatalogModelsOtherThanInkling_KeepTheirOwnRuntimeFamilies()
    {
        Assert.Equal(
            new[] { LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalModelCatalog.Inkling2MiniQ4KXlModelId },
            LocalModelCatalog.Models.Where(model => model.RuntimeFamily == Family).Select(model => model.Id));
    }

    private static void AssertReleaseArtifact(PinnedArtifact artifact, string file, long size, string sha)
    {
        GitHubReleaseSource source = Assert.IsType<GitHubReleaseSource>(artifact.Source);
        Assert.Equal("ggml-org/llama.cpp", source.RepositoryId);
        Assert.Equal("b13075", source.ReleaseTag);
        Assert.Equal(ReleaseCommit, source.CommitSha);
        Assert.Equal(file, artifact.RelativePath);
        Assert.Equal(size, artifact.SizeBytes);
        Assert.Equal(sha, artifact.Sha256.Value);
        Assert.Equal(
            $"https://github.com/ggml-org/llama.cpp/releases/download/b13075/{file}",
            artifact.DownloadUri.AbsoluteUri);
    }
}
