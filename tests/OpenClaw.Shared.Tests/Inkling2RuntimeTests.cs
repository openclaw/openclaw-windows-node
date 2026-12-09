using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// Pins the Inkling 2 Mini llama.cpp runtime family and the CUDA driver version the probe
/// reports for its major.minor gate.
/// </summary>
public class Inkling2RuntimeTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private const string Family = LlamaRuntimeCatalog.Inkling2RuntimeFamily;
    private const string ReleaseCommit = "c1d374661d60cfe7c5902daa29324c1c70aa4b1a";

    [Theory]
    [InlineData(RuntimeArchitecture.X64, LlamaRuntimeCatalog.Inkling2X64RuntimeId, "inkling2-b12957-cuda13.5-x64")]
    [InlineData(RuntimeArchitecture.Arm64, LlamaRuntimeCatalog.Inkling2Arm64RuntimeId, "inkling2-b12957-cuda13.5-arm64")]
    public void Find_ReturnsTheInklingRuntimeForEachSupportedArchitecture(
        RuntimeArchitecture architecture,
        string expectedId,
        string literalId)
    {
        LlamaRuntimeVariant runtime = Assert.IsType<LlamaRuntimeVariant>(LlamaRuntimeCatalog.Find(architecture, Family));

        Assert.Equal(literalId, expectedId);
        Assert.Equal(expectedId, runtime.Id);
        Assert.Equal(architecture, runtime.Architecture);
        Assert.Equal("inkling2-loop", runtime.Family);
        Assert.Equal("b12957", runtime.ReleaseTag);
        Assert.Equal(new Version(13, 5), runtime.CudaVersion);
        Assert.True(runtime.RequiresDriverCudaMinorVersion);
        Assert.Same(runtime, LlamaRuntimeCatalog.FindInstalled(runtime.Id));
        Assert.DoesNotContain(runtime, LlamaRuntimeCatalog.Variants);
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X86)]
    [InlineData(RuntimeArchitecture.Arm)]
    public void Find_HasNoInklingRuntimeForAnUnsupportedArchitecture(RuntimeArchitecture architecture)
    {
        Assert.Null(LlamaRuntimeCatalog.Find(architecture, Family));
    }

    [Fact]
    public void FindInstalled_RejectsANearMissInklingRuntimeId()
    {
        Assert.Null(LlamaRuntimeCatalog.FindInstalled("inkling2-b12957-cuda13.5-X64"));
        Assert.Null(LlamaRuntimeCatalog.FindInstalled("inkling2-b12957-cuda13.4-x64"));
    }

    [Theory]
    [InlineData(RuntimeArchitecture.X64,
        "llama-b12957-bin-win-cuda-13.5-x64.zip", 234_760_892L,
        "665cc5deb6500034c18b050c04b0bffca6f3d1619afa6515d503459ed3540d1a",
        "cudart-llama-bin-win-cuda-13.5-x64.zip", 426_314_199L,
        "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba")]
    [InlineData(RuntimeArchitecture.Arm64,
        "llama-b12957-bin-win-cuda-13.5-arm64.zip", 221_884_232L,
        "c87230437d5f0583215be5913865dddd6e599fddecab8011de3305ca342928d2",
        "cudart-llama-bin-win-cuda-13.5-arm64.zip", 278_821_062L,
        "f89e7b2457f627d052dd99f42205ddfd01964454809754cdc649cffc74320dca")]
    public void Artifacts_ArePinnedToTheB12957Release(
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
    public void ExistingRuntimes_AreUnchangedAndGateOnTheCudaMajorVersionOnly()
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
        Assert.All(existing, runtime =>
        {
            Assert.False(runtime.RequiresDriverCudaMinorVersion, runtime.Id);
            Assert.NotEqual(Family, runtime.Family);
        });
        Assert.All(LlamaRuntimeCatalog.Variants, runtime => Assert.Equal(LlamaRuntimeCatalog.ReleaseTag, runtime.ReleaseTag));
    }

    [Fact]
    public void CatalogModelsOtherThanInkling_KeepTheirOwnRuntimeFamilies()
    {
        Assert.Equal(
            new[] { LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalModelCatalog.Inkling2MiniQ4KXlModelId },
            LocalModelCatalog.Models.Where(model => model.RuntimeFamily == Family).Select(model => model.Id));
    }

    [Theory]
    [InlineData(13050, 13, 5)]
    [InlineData(13040, 13, 4)]
    [InlineData(13000, 13, 0)]
    [InlineData(12080, 12, 8)]
    [InlineData(14010, 14, 1)]
    public void ParseCudaDriverVersion_SplitsMajorAndMinor(int encoded, int major, int minor)
    {
        Assert.Equal((major, minor), NvcudaDriver.ParseCudaDriverVersion(encoded));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void ParseCudaDriverVersion_RejectsANonPositiveVersion(int encoded)
    {
        Assert.Null(NvcudaDriver.ParseCudaDriverVersion(encoded));
    }

    [Fact]
    public void Probe_CopiesTheDriverMajorAndMinorVersionOntoEveryGpu()
    {
        var reader = new VersionedCudaDeviceReader { DeviceCount = 2, CudaVersion = (13, 5) };

        HostHardwareInfo hardware = new CudaHostHardwareProbe(reader).Probe();

        Assert.Equal(2, hardware.Gpus.Count);
        Assert.All(hardware.Gpus, gpu =>
        {
            Assert.Equal(13, gpu.CudaMajorVersion);
            Assert.Equal(5, gpu.CudaMinorVersion);
        });
    }

    [Fact]
    public void Probe_CopiesTheDriverVersionOntoAnUnidentifiedGpu()
    {
        var reader = new VersionedCudaDeviceReader { CudaVersion = (13, 5), HasDeviceHandle = false };

        GpuInfo gpu = Assert.Single(new CudaHostHardwareProbe(reader).Probe().Gpus);

        Assert.Equal(CudaHostHardwareProbe.UnidentifiedGpuName, gpu.Name);
        Assert.Equal(13, gpu.CudaMajorVersion);
        Assert.Equal(5, gpu.CudaMinorVersion);
    }

    [Fact]
    public void Probe_UnreadableDriverVersionLeavesBothPartsUnknown()
    {
        var reader = new VersionedCudaDeviceReader { CudaVersion = null };

        GpuInfo gpu = Assert.Single(new CudaHostHardwareProbe(reader).Probe().Gpus);

        Assert.Null(gpu.CudaMajorVersion);
        Assert.Null(gpu.CudaMinorVersion);
    }

    private static void AssertReleaseArtifact(PinnedArtifact artifact, string file, long size, string sha)
    {
        GitHubReleaseSource source = Assert.IsType<GitHubReleaseSource>(artifact.Source);
        Assert.Equal("ggml-org/llama.cpp", source.RepositoryId);
        Assert.Equal("b12957", source.ReleaseTag);
        Assert.Equal(ReleaseCommit, source.CommitSha);
        Assert.Equal(file, artifact.RelativePath);
        Assert.Equal(size, artifact.SizeBytes);
        Assert.Equal(sha, artifact.Sha256.Value);
        Assert.Equal(
            $"https://github.com/ggml-org/llama.cpp/releases/download/b12957/{file}",
            artifact.DownloadUri.AbsoluteUri);
    }

    private sealed class VersionedCudaDeviceReader : ICudaDeviceReader
    {
        public int DeviceCount { get; init; } = 1;
        public (int Major, int Minor)? CudaVersion { get; init; }
        public bool HasDeviceHandle { get; init; } = true;

        public CudaDriverAvailability TryInitialize() => CudaDriverAvailability.Ready;

        public int? TryReadDeviceCount() => DeviceCount;

        public (int Major, int Minor)? TryReadCudaVersion() => CudaVersion;

        public int? TryReadDeviceHandle(int ordinal) => HasDeviceHandle ? ordinal : null;

        public string? TryReadDeviceName(int device) => "NVIDIA GeForce RTX 5080";

        public string? TryReadDeviceUuid(int device) => $"GPU-versioned-{device}";

        public (long FreeBytes, long TotalBytes)? TryReadMemoryInfo(int device) => (16 * GiB, 16 * GiB);
    }
}
