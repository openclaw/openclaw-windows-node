// <summary>
// Pins the llama.cpp runtime family built against CUDA 13.5, for the catalog models that need
// a newer llama.cpp than the stable runtime: Inkling 2 Mini (the `inkling2_loop`
// architecture). It is a separate family, so every earlier model keeps its own pinned
// runtime untouched. This is the first cataloged runtime built against CUDA 13.5;
// see LlamaRuntimeVariant.RequiresDriverCudaMinorVersion for the driver gate that comes with it.
// Usage:
//   LlamaRuntimeVariant? runtime = LlamaRuntimeCatalog.Find(architecture, LlamaRuntimeCatalog.Cuda135RuntimeFamily);
//   LlamaRuntimeVariant? installed = LlamaRuntimeCatalog.FindInstalled(receipt.RuntimeId);
// </summary>

using System.Runtime.InteropServices;

namespace OpenClaw.Shared.Inference.Catalog;

public static partial class LlamaRuntimeCatalog
{
    /// <summary>The family name is independent of the pinned release, so a later bump keeps it.</summary>
    public const string Cuda135RuntimeFamily = "llama.cpp-cuda13.5";
    // The release NVIDIA's v0.75 Inkling 2 Mini recipe names.
    public const string Cuda135ReleaseTag = "b13075";
    public const string Cuda135ReleaseCommitSha = "c0bdc415ba4e845d6d26dc952148a2be50bd4201";
    public const string Cuda135X64RuntimeId = "b13075-cuda13.5-x64";
    public const string Cuda135Arm64RuntimeId = "b13075-cuda13.5-arm64";

    // Upstream publishes no CUDA 13.4 Windows build after b12588, so this family
    // needs a driver that reports CUDA 13.5 or newer.
    private static readonly Version s_cuda135Version = new(13, 5);

    private static readonly GitHubReleaseSource s_cuda135Source = new(
        "ggml-org/llama.cpp",
        Cuda135ReleaseTag,
        Cuda135ReleaseCommitSha);

    private static readonly LlamaRuntimeVariant s_cuda135X64 = Cuda135Variant(
        Cuda135X64RuntimeId,
        Architecture.X64,
        Cuda135Artifact(
            "llama-b13075-cuda13.5-x64",
            ArtifactRole.RuntimeBinary,
            "llama-b13075-bin-win-cuda-13.5-x64.zip",
            235_323_749,
            "febb7f6384b2a13353f832e218e303d3152bce8e986b44520f29bdb3b2333dd4"),
        Cuda135Artifact(
            "cudart-b13075-cuda13.5-x64",
            ArtifactRole.RuntimeDependency,
            "cudart-llama-bin-win-cuda-13.5-x64.zip",
            426_314_199,
            "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba"),
        Cuda135X64RuntimeFiles());

    private static readonly LlamaRuntimeVariant s_cuda135Arm64 = Cuda135Variant(
        Cuda135Arm64RuntimeId,
        Architecture.Arm64,
        Cuda135Artifact(
            "llama-b13075-cuda13.5-arm64",
            ArtifactRole.RuntimeBinary,
            "llama-b13075-bin-win-cuda-13.5-arm64.zip",
            222_445_442,
            "ea81b2be0c7b6be645c450c0d445c99acb604281fa36af575f4fba4c25a686ca"),
        Cuda135Artifact(
            "cudart-b13075-cuda13.5-arm64",
            ArtifactRole.RuntimeDependency,
            "cudart-llama-bin-win-cuda-13.5-arm64.zip",
            278_821_062,
            "f89e7b2457f627d052dd99f42205ddfd01964454809754cdc649cffc74320dca"),
        Cuda135Arm64RuntimeFiles());

    /// <summary>The CUDA 13.5 runtime for an architecture: x64 for discrete GPUs, ARM64 for RTX Spark.</summary>
    private static LlamaRuntimeVariant? FindCuda135(Architecture architecture) => architecture switch
    {
        Architecture.X64 => s_cuda135X64,
        Architecture.Arm64 => s_cuda135Arm64,
        _ => null,
    };

    private static LlamaRuntimeVariant? FindInstalledCuda135(string id) =>
        string.Equals(s_cuda135X64.Id, id, StringComparison.Ordinal) ? s_cuda135X64
        : string.Equals(s_cuda135Arm64.Id, id, StringComparison.Ordinal) ? s_cuda135Arm64
        : null;

    private static LlamaRuntimeVariant Cuda135Variant(
        string id,
        Architecture architecture,
        PinnedArtifact runtimeBinary,
        PinnedArtifact runtimeDependency,
        IReadOnlyList<LlamaRuntimeFile> requiredFiles) =>
        new(
            id,
            architecture,
            s_cuda135Version,
            Array.AsReadOnly(new[] { runtimeBinary, runtimeDependency }),
            releaseTag: Cuda135ReleaseTag,
            requiredFiles: requiredFiles,
            family: Cuda135RuntimeFamily,
            requiresDriverCudaMinorVersion: true);

    private static PinnedArtifact Cuda135Artifact(
        string id,
        ArtifactRole role,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            role,
            s_cuda135Source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);

    // Sizes and digests of the files llama-server loads, hashed from the two pinned
    // b13075 archives above (CUDA runtime archive first, then the llama.cpp archive). The
    // llama.cpp archive also ships the other tools' executables and their *-impl.dll
    // libraries, which llama-server does not load and setup does not verify.
    private static IReadOnlyList<LlamaRuntimeFile> Cuda135X64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 55_212_656, "db5a1d5a0ed0ef126e005fc7449d3584353aaeb8739a18d716fe74be1254a3da"),
        RuntimeFile("cublasLt64_13.dll", 499_102_832, "ca478e1ea932f883ef4fc284f8f33d910079df4e77f9a2ec38d9b4387795f96f"),
        RuntimeFile("cudart64_13.dll", 551_024, "16ab35d8150b6105b7e49da264d360db4ece090157ad48d226c1dc7254136008"),
        RuntimeFile("ggml-base.dll", 856_064, "758526afb9121c31cd6c8dfdbec38ab7b3439ec23ef4d2986d5f1ff1b2523427"),
        RuntimeFile("ggml-cpu-alderlake.dll", 1_511_936, "3595b41d6f40e30dcd4e4492b7f665a0befddfca68d4323c22315c251d1bfda3"),
        RuntimeFile("ggml-cpu-cannonlake.dll", 1_747_456, "c69f3fc96ac6e2cdce550ea79990eb4134615d1400ec47a3f49be71b83829a7c"),
        RuntimeFile("ggml-cpu-cascadelake.dll", 1_716_736, "81c8940b7b9264977c818a6656b36c18e666b7a151260ed5202ad7da74a9743a"),
        RuntimeFile("ggml-cpu-cooperlake.dll", 1_725_952, "a10a80329115656fde1dcf0b02a1a795e5d78e93651923f3a4905b8a28a5df44"),
        RuntimeFile("ggml-cpu-haswell.dll", 1_518_080, "24a699a6d62fe5fe728239085f5e92517a394ec20035035b2f279add9e17f823"),
        RuntimeFile("ggml-cpu-icelake.dll", 1_724_928, "292a37dabfc1aeb07b0b6a869d0bfdfbb6048deab1745779a43695cb9f36de1b"),
        RuntimeFile("ggml-cpu-ivybridge.dll", 1_383_936, "58a66cf0eab68a5207394ddd7fb1edb5c27419b093d04af95ba6de2b7e0f101f"),
        RuntimeFile("ggml-cpu-piledriver.dll", 1_378_816, "66bff71d0781fdfa1dc318ddfc91022be72edc31dc1a575678dc2b11c27dbbf1"),
        RuntimeFile("ggml-cpu-sandybridge.dll", 1_355_264, "f0da054f129a03ca4ac8967d4fedde28e56cb1a3e43a73cb513050a08197e3d2"),
        RuntimeFile("ggml-cpu-sapphirerapids.dll", 2_004_480, "574cf99ce2c47b641e180bd151a65b3ec7af6aa6bee811e69a5c881e6e956d45"),
        RuntimeFile("ggml-cpu-skylakex.dll", 1_738_752, "308d03a57f0d082419ad256dc584bf02c959d5d1772375745c2b90eee1fe1b18"),
        RuntimeFile("ggml-cpu-sse42.dll", 977_408, "466ea74ec1e6a0e318d986ff595c6fbb175255ae735e07a992b8e76925870955"),
        RuntimeFile("ggml-cpu-x64.dll", 970_240, "e228b8b063f6cdfd6053a3e79c7f8c98dcb88600d9a1618a048550cdda7478ed"),
        RuntimeFile("ggml-cpu-zen4.dll", 1_734_656, "5a7fff2f911a0bf358f28bf785d0e5a55082ae698c893bb0c73719e36489cfd4"),
        RuntimeFile("ggml-cuda.dll", 226_143_232, "f48f5182a33542d8014527d1967abfc19c59512454412695f5190aa868e5e0e6"),
        RuntimeFile("ggml-rpc.dll", 249_344, "1449f45383026902362ce3633a5cd5e9486d524f1681f6ecc8115c95bf30338d"),
        RuntimeFile("ggml.dll", 78_848, "d2c60fdceb499dfe37c6bc6e2f3e3591e9f5caa3937c326876b0b55614593e79"),
        RuntimeFile("libomp.dll", 856_064, "1e4222f195d84e7355109d778e751dfe3c085e42c947f7fe3d7853181329dd40"),
        RuntimeFile("llama-common.dll", 8_871_424, "4c0894768fdf248cc1de14248e2947e75ef1ab5216592e265d2bdc176e389690"),
        RuntimeFile("llama-server-impl.dll", 10_173_952, "3cdedc22e462a09f8504e118b087860ae3efc1a2721c865556ab8b8e64367624"),
        RuntimeFile("llama-server.exe", 10_240, "9d404b55eeb8a2242c3706ae12b355f268ec619cbe5d2b89d610f8740d966afe"),
        RuntimeFile("llama.dll", 4_335_616, "b61e4d64067d43fcf4ead0d31e4152cf6ac63cd137ddb23d0a2fabf9fac16882"),
        RuntimeFile("mtmd.dll", 3_096_064, "c4e7a1fc372c201d748c027c730c84b0a3d50f90e840e2145c0990b900460113"),
    ];

    private static IReadOnlyList<LlamaRuntimeFile> Cuda135Arm64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 34_663_536, "c5816a1b53e1eb250e49a710ea6428083fbcaf95c74bd76252906905c26074dd"),
        RuntimeFile("cublasLt64_13.dll", 343_527_536, "45cd1ea367483d0a9608a4540b01526a637073cba250dd11dd420831a838d2e3"),
        RuntimeFile("cudart64_13.dll", 607_344, "979768ea1c936965b29e22545509724230801599a34ab879b1601bab7cfb768f"),
        RuntimeFile("ggml-base.dll", 724_480, "ce604d403d54f22a1c81d4fd3ff249ab88e8fd2f92ce091c193c1153135a7ce9"),
        RuntimeFile("ggml-cpu.dll", 902_144, "eeee6efb43f333158e0a9e73fdf0b74e24080c7edaa2397db706a80d2417b863"),
        RuntimeFile("ggml-cuda.dll", 224_079_872, "5dbda810c95a53e16f9864438848cb0a817ec057e9836910b38832628fa690ee"),
        RuntimeFile("ggml-rpc.dll", 231_424, "ee7b174dec1522b38ed3c8f3c32ff686a48abea5c4b52cd8c459bab78caccb5a"),
        RuntimeFile("ggml.dll", 70_144, "e758cd2210ddf4d9c46709e925ddd9f29225905b6a27e4ab374268d0971c012a"),
        RuntimeFile("libomp.dll", 786_432, "190b39fe8c05d985b1dce3fd01f35ce1327954562c4e128b1d107e5033f83d61"),
        RuntimeFile("llama-common.dll", 7_756_800, "0df22cfa8d304c8e6ac2c327e0af453a355aecdb4272c85975d0cd7b5cde2050"),
        RuntimeFile("llama-server-impl.dll", 9_157_120, "c44758d057964d17088cf32236a96796f33519b38f06b1fbd39777730094128b"),
        RuntimeFile("llama-server.exe", 10_752, "6772e2868685ae2ed0040f896512e44d4992ce4d69c737cfdbd7ade3822df422"),
        RuntimeFile("llama.dll", 3_781_120, "7e52e46e2f9580477ecd14b22e802fafa9f7098b05547832bb727f4afeb9a465"),
        RuntimeFile("mtmd.dll", 2_581_504, "7bfb4d735be7da6d099d7199c8c21085deaaee3442b62d213a19c2c485436f06"),
    ];
}
