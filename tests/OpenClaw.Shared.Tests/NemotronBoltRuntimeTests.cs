using OpenClaw.Shared.Inference.Catalog;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

public class NemotronBoltRuntimeTests
{
    private const string BoltFamily = LlamaRuntimeCatalog.NemotronBoltRuntimeFamily;

    [Fact]
    public void ExplicitBolt_UsesDedicatedNativeArm64Runtime()
    {
        var runtime = Assert.IsType<LlamaRuntimeVariant>(LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64, BoltFamily));

        Assert.Equal(LlamaRuntimeCatalog.NemotronBoltArm64RuntimeId, runtime.Id);
        Assert.Equal(RuntimeArchitecture.Arm64, runtime.Architecture);
        Assert.Contains(runtime.RequiredFiles, file => file.FileName == "libomp.dll");
        Assert.NotNull(LlamaRuntimeCatalog.FindInstalled(runtime.Id));
        Assert.DoesNotContain(runtime, LlamaRuntimeCatalog.Variants);
    }

    [Fact]
    public void OtherSelections_KeepStableRuntime()
    {
        Assert.Same(LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64),
            LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64, "llama.cpp"));
        Assert.Same(BonsaiRuntimeCatalog.X64,
            LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64, BonsaiRuntimeCatalog.Family));
        Assert.Null(LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64, "unknown-family"));
    }

    [Fact]
    public void ExplicitBolt_UnsupportedArchitectureHasNoRuntimeFallback()
    {
        Assert.Null(LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64, BoltFamily));
    }

    [Fact]
    public void ExplicitBolt_ReusesBytePinnedCuda134Dependency()
    {
        // Bolt's b11700 build targets CUDA 13.4, which the b11320 release published.
        // Its pin must keep that release's URL rather than follow the stable runtime.
        var runtime = Assert.IsType<LlamaRuntimeVariant>(LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64, BoltFamily));
        var cuda134 = Assert.IsType<LlamaRuntimeVariant>(LlamaRuntimeCatalog.FindInstalled("b11320-cuda13-arm64"));

        PinnedArtifact dependency = runtime.Artifacts.Single(a => a.Role == ArtifactRole.RuntimeDependency);
        Assert.Equal(cuda134.Artifacts.Single(a => a.Role == ArtifactRole.RuntimeDependency), dependency);
        Assert.Equal(
            "https://github.com/ggml-org/llama.cpp/releases/download/b11320/cudart-llama-bin-win-cuda-13.4-arm64.zip",
            dependency.DownloadUri.AbsoluteUri);
    }
}
