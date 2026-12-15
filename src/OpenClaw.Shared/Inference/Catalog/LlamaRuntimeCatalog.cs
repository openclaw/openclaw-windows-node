using System.Collections.ObjectModel;
using System.Runtime.InteropServices;

namespace OpenClaw.Shared.Inference.Catalog;

/// <summary>A byte-pinned file in the runnable llama.cpp payload.</summary>
public sealed record LlamaRuntimeFile(string FileName, long SizeBytes, Sha256Digest Sha256);

/// <summary>A native Windows llama.cpp runtime and every archive required to execute it.</summary>
public sealed record LlamaRuntimeVariant
{
    public LlamaRuntimeVariant(
        string id,
        Architecture architecture,
        Version cudaVersion,
        IReadOnlyList<PinnedArtifact> artifacts,
        string? releaseTag = null,
        IReadOnlyList<LlamaRuntimeFile>? requiredFiles = null,
        string family = "llama.cpp")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(cudaVersion);
        ArgumentNullException.ThrowIfNull(artifacts);
        if (architecture is not (Architecture.X64 or Architecture.Arm64))
            throw new ArgumentOutOfRangeException(nameof(architecture), "Only native Windows x64 and ARM64 runtimes are cataloged.");
        if (cudaVersion.Major != 13)
            throw new ArgumentOutOfRangeException(nameof(cudaVersion), "The qualified runtime requires CUDA 13.");
        if (artifacts.Count != 2 ||
            artifacts.Count(artifact => artifact.Role == ArtifactRole.RuntimeBinary) != 1 ||
            artifacts.Count(artifact => artifact.Role == ArtifactRole.RuntimeDependency) != 1)
        {
            throw new ArgumentException(
                "A CUDA runtime variant requires one llama.cpp archive and one CUDA runtime archive.",
                nameof(artifacts));
        }

        Id = id;
        Architecture = architecture;
        CudaVersion = cudaVersion;
        Artifacts = artifacts;
        ReleaseTag = releaseTag ?? LlamaRuntimeCatalog.ReleaseTag;
        RequiredFiles = requiredFiles ?? [];
        Family = family;
    }

    public string Id { get; }
    public string Family { get; }
    public Architecture Architecture { get; }
    public Version CudaVersion { get; }
    public IReadOnlyList<PinnedArtifact> Artifacts { get; }
    public IReadOnlyList<LlamaRuntimeFile> RequiredFiles { get; }
    /// <summary>
    /// The llama.cpp release this variant was pinned from. Equals
    /// <see cref="LlamaRuntimeCatalog.ReleaseTag"/> for the current runtime and
    /// keeps its own older value for a retired one, so an installed receipt is
    /// validated against the release it actually recorded.
    /// </summary>
    public string ReleaseTag { get; }
    public long TotalDownloadSizeBytes => Artifacts.Sum(artifact => artifact.SizeBytes);
}

/// <summary>
/// Integrity-pinned native Windows llama.cpp builds routed by Windows CPU
/// architecture. Unsupported hardware does not receive a CPU or Vulkan fallback.
/// </summary>
public static partial class LlamaRuntimeCatalog
{
    public const string ReleaseTag = "b13075";
    public const string ReleaseCommitSha = "c0bdc415ba4e845d6d26dc952148a2be50bd4201";
    public const string ServerExecutableName = "llama-server.exe";
    public const string ServerImplementationLibraryName = "llama-server-impl.dll";
    public const string X64RuntimeId = "b13075-cuda13-x64";
    public const string Arm64RuntimeId = "b13075-cuda13-arm64";

    public static GitHubReleaseSource Source { get; } = new(
        "ggml-org/llama.cpp",
        ReleaseTag,
        ReleaseCommitSha);

    private static readonly ReadOnlyCollection<LlamaRuntimeVariant> s_variants = Array.AsReadOnly(
        new[]
        {
            new LlamaRuntimeVariant(
                X64RuntimeId,
                Architecture.X64,
                new Version(13, 5),
                Array.AsReadOnly(
                    new[]
                    {
                        RuntimeArtifact(
                            "llama-b13075-cuda13-x64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b13075-bin-win-cuda-13.5-x64.zip",
                            235_323_749,
                            "febb7f6384b2a13353f832e218e303d3152bce8e986b44520f29bdb3b2333dd4"),
                        RuntimeArtifact(
                            "cudart-b13075-cuda13-x64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.5-x64.zip",
                            426_314_199,
                            "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba"),
                    }),
                requiredFiles: X64RuntimeFiles()),
            new LlamaRuntimeVariant(
                Arm64RuntimeId,
                Architecture.Arm64,
                new Version(13, 5),
                Array.AsReadOnly(
                    new[]
                    {
                        RuntimeArtifact(
                            "llama-b13075-cuda13-arm64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b13075-bin-win-cuda-13.5-arm64.zip",
                            222_445_442,
                            "ea81b2be0c7b6be645c450c0d445c99acb604281fa36af575f4fba4c25a686ca"),
                        RuntimeArtifact(
                            "cudart-b13075-cuda13-arm64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.5-arm64.zip",
                            278_821_062,
                            "f89e7b2457f627d052dd99f42205ddfd01964454809754cdc649cffc74320dca"),
                    }),
                requiredFiles: Arm64RuntimeFiles()),
        });

    // Retired from new installs and never offered or selected. These exist only so a
    // managed installation recorded before the runtime bump keeps resolving its own
    // receipt and stays launchable until setup upgrades it. Pins are reproduced
    // exactly as they were installed; nothing is remapped.
    private const string LegacyB13001ReleaseTag = "b13001";
    private static GitHubReleaseSource LegacyB13001Source { get; } = new(
        "ggml-org/llama.cpp",
        LegacyB13001ReleaseTag,
        "fb8774a79f7138415cb6d48d5fc85c632bfcdc0f");

    private const string LegacyB11320ReleaseTag = "b11320";
    private const string LegacyB11320RuntimeIdX64 = "b11320-cuda13-x64";
    private const string LegacyB11320RuntimeIdArm64 = "b11320-cuda13-arm64";
    private const string LegacyB11320ReleaseCommitSha = "b8f96c3e82284028cb077811ed1666caac3c5bac";

    private static GitHubReleaseSource LegacyB11320Source { get; } = new(
        "ggml-org/llama.cpp",
        LegacyB11320ReleaseTag,
        LegacyB11320ReleaseCommitSha);

    private const string LegacyB11026ReleaseTag = "b11026";
    private const string LegacyB11026RuntimeIdX64 = "b11026-cuda13-x64";
    private const string LegacyB11026RuntimeIdArm64 = "b11026-cuda13-arm64";

    private static GitHubReleaseSource LegacyB11026Source { get; } = new(
        "ggml-org/llama.cpp",
        LegacyB11026ReleaseTag,
        "b49650adb31f2e49a0d76113aeb1792134fd8413");

    private const string LegacyB10655ReleaseTag = "b10655";
    private const string LegacyB10655RuntimeIdX64 = "b10655-cuda13-x64";
    private const string LegacyB10655RuntimeIdArm64 = "b10655-cuda13-arm64";

    private static GitHubReleaseSource LegacyB10655Source { get; } = new(
        "ggml-org/llama.cpp",
        LegacyB10655ReleaseTag,
        "cb300598d5f90189cb69d2702f4930aaf99d32a2");

    private static readonly ReadOnlyCollection<LlamaRuntimeVariant> s_legacyVariants = Array.AsReadOnly(
        new[]
        {
            new LlamaRuntimeVariant(
                LegacyB10655RuntimeIdX64,
                Architecture.X64,
                new Version(13, 3),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB10655Artifact(
                            "llama-b10655-cuda13-x64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b10655-bin-win-cuda-13.3-x64.zip",
                            146_478_045,
                            "be61636141327b3ca4d437c17489fd69964838a31a5fe3e97400f0dcd9f669dc"),
                        LegacyB10655Artifact(
                            "cudart-b10655-cuda13-x64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.3-x64.zip",
                            390_970_417,
                            "1462a050eb4c684921ba51dcc4cc488a036674c3e73e9945ee705b854808d03e"),
                    }),
                LegacyB10655ReleaseTag),
            new LlamaRuntimeVariant(
                LegacyB10655RuntimeIdArm64,
                Architecture.Arm64,
                new Version(13, 4),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB10655Artifact(
                            "llama-b10655-cuda13-arm64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b10655-bin-win-cuda-13.4-arm64.zip",
                            140_055_278,
                            "567e61b4129e0d5b0580e5d3ea86b82ab5b6bee745ee02f69b58af799b49a582"),
                        LegacyB10655Artifact(
                            "cudart-b10655-cuda13-arm64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.4-arm64.zip",
                            153_318_797,
                            "5a40dc7c5fa3d0a80ceeba4f16f9e8d25d87bcf1399c9233588953c43436c33c"),
                    }),
                LegacyB10655ReleaseTag),
            new LlamaRuntimeVariant(
                LegacyB11026RuntimeIdX64,
                Architecture.X64,
                new Version(13, 4),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB11026Artifact(
                            "llama-b11026-cuda13-x64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b11026-bin-win-cuda-13.4-x64.zip",
                            150_102_391,
                            "6799f0962d066c54aee3773f0e5efa0076e46418695c0f4f6d24a38e7007dfb1"),
                        LegacyB11026Artifact(
                            "cudart-b11026-cuda13-x64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.4-x64.zip",
                            423_535_356,
                            "738f8c251ac22b70c3ae6f83a10cf222725df0395246a2cf58f32bdb85fbe668"),
                    }),
                LegacyB11026ReleaseTag,
                requiredFiles: LegacyB11026X64RuntimeFiles()),
            new LlamaRuntimeVariant(
                LegacyB11026RuntimeIdArm64,
                Architecture.Arm64,
                new Version(13, 4),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB11026Artifact(
                            "llama-b11026-cuda13-arm64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b11026-bin-win-cuda-13.4-arm64.zip",
                            142_993_717,
                            "d4a31d05b4fe997872020d81e8482e7712c7c254ec9c7ccdb9597ae2a31e6728"),
                        LegacyB11026Artifact(
                            "cudart-b11026-cuda13-arm64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.4-arm64.zip",
                            153_262_407,
                            "642dcde8805b3e3165ca710a5443b3b4044b27d96bd3ee3132473988c9bcb774"),
                    }),
                LegacyB11026ReleaseTag,
                requiredFiles: LegacyB11026Arm64RuntimeFiles()),
            new LlamaRuntimeVariant(
                LegacyB11320RuntimeIdX64,
                Architecture.X64,
                new Version(13, 4),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB11320Artifact(
                            "llama-b11320-cuda13-x64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b11320-bin-win-cuda-13.4-x64.zip",
                            152_787_584,
                            "75afa9d56077ebbd7a6123e923e8b6e82d4f4b1e53947ce04ca14ccbbfbba9c0"),
                        LegacyB11320Artifact(
                            "cudart-b11320-cuda13-x64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.4-x64.zip",
                            423_535_356,
                            "738f8c251ac22b70c3ae6f83a10cf222725df0395246a2cf58f32bdb85fbe668"),
                    }),
                LegacyB11320ReleaseTag,
                requiredFiles: LegacyB11320X64RuntimeFiles()),
            new LlamaRuntimeVariant(
                LegacyB11320RuntimeIdArm64,
                Architecture.Arm64,
                new Version(13, 4),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB11320Artifact(
                            "llama-b11320-cuda13-arm64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b11320-bin-win-cuda-13.4-arm64.zip",
                            144_946_754,
                            "9fcf3fb79c7d107b2fc60cff6e5947b133c965ca071ba0f8b05f641308b8e660"),
                        LegacyB11320Artifact(
                            "cudart-b11320-cuda13-arm64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.4-arm64.zip",
                            153_262_407,
                            "642dcde8805b3e3165ca710a5443b3b4044b27d96bd3ee3132473988c9bcb774"),
                    }),
                LegacyB11320ReleaseTag,
                requiredFiles: LegacyB11320Arm64RuntimeFiles()),
            new LlamaRuntimeVariant(
                "b13001-cuda13-x64",
                Architecture.X64,
                new Version(13, 5),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB13001Artifact(
                            "llama-b13001-cuda13-x64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b13001-bin-win-cuda-13.5-x64.zip",
                            234_802_716,
                            "e51be2be232505f4c94e715af428cb72d948cc605b04d8acd87701941086ffd0"),
                        LegacyB13001Artifact(
                            "cudart-b13001-cuda13-x64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.5-x64.zip",
                            426_314_199,
                            "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba"),
                    }),
                LegacyB13001ReleaseTag,
                requiredFiles: LegacyB13001X64RuntimeFiles()),
            new LlamaRuntimeVariant(
                "b13001-cuda13-arm64",
                Architecture.Arm64,
                new Version(13, 5),
                Array.AsReadOnly(
                    new[]
                    {
                        LegacyB13001Artifact(
                            "llama-b13001-cuda13-arm64",
                            ArtifactRole.RuntimeBinary,
                            "llama-b13001-bin-win-cuda-13.5-arm64.zip",
                            221_923_892,
                            "65437c507716b65eacc2ee8fd559fb57c819c019ffd21a12272933303b7f95ed"),
                        LegacyB13001Artifact(
                            "cudart-b13001-cuda13-arm64",
                            ArtifactRole.RuntimeDependency,
                            "cudart-llama-bin-win-cuda-13.5-arm64.zip",
                            278_821_062,
                            "f89e7b2457f627d052dd99f42205ddfd01964454809754cdc649cffc74320dca"),
                    }),
                LegacyB13001ReleaseTag,
                requiredFiles: LegacyB13001Arm64RuntimeFiles()),
        });

    public static IReadOnlyList<LlamaRuntimeVariant> Variants => s_variants;

    public static LlamaRuntimeVariant? Find(Architecture architecture) =>
        s_variants.SingleOrDefault(variant => variant.Architecture == architecture);

    public static LlamaRuntimeVariant? Find(Architecture architecture, string family) =>
        family == NemotronBoltRuntimeFamily
            ? architecture == Architecture.Arm64 ? s_nemotronBoltArm64 : null
            : family == BonsaiRuntimeCatalog.Family
                ? BonsaiRuntimeCatalog.Find(architecture)
                : family == "llama.cpp" ? Find(architecture) : null;

    /// <summary>
    /// Resolves a runtime id from an already-installed receipt, including a retired
    /// runtime from before the last version bump. Use this only on installed-receipt
    /// validation and launch paths. Selection and acquisition must keep using
    /// <see cref="Find(Architecture, string)"/> and <see cref="Variants"/> so a retired runtime is never
    /// installed again.
    /// </summary>
    public static LlamaRuntimeVariant? FindInstalled(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : s_variants.SingleOrDefault(variant => string.Equals(variant.Id, id, StringComparison.Ordinal))
                ?? (string.Equals(BonsaiRuntimeCatalog.X64.Id, id, StringComparison.Ordinal) ? BonsaiRuntimeCatalog.X64 : null)
                ?? (string.Equals(s_nemotronBoltArm64.Id, id, StringComparison.Ordinal) ? s_nemotronBoltArm64 : null)
                ?? s_legacyVariants.SingleOrDefault(variant => string.Equals(variant.Id, id, StringComparison.Ordinal));

    private static IReadOnlyList<LlamaRuntimeFile> X64RuntimeFiles() =>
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

    private static IReadOnlyList<LlamaRuntimeFile> Arm64RuntimeFiles() =>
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

    private static IReadOnlyList<LlamaRuntimeFile> LegacyB13001X64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 55_212_656, "db5a1d5a0ed0ef126e005fc7449d3584353aaeb8739a18d716fe74be1254a3da"),
        RuntimeFile("cublasLt64_13.dll", 499_102_832, "ca478e1ea932f883ef4fc284f8f33d910079df4e77f9a2ec38d9b4387795f96f"),
        RuntimeFile("cudart64_13.dll", 551_024, "16ab35d8150b6105b7e49da264d360db4ece090157ad48d226c1dc7254136008"),
        RuntimeFile("ggml-base.dll", 856_064, "80092ecab20bf62ad5b449aa9322089fdc132cb2c5314d2c7af43e1de6056bee"),
        RuntimeFile("ggml-cpu-alderlake.dll", 1_510_912, "89e909487301664b500e4e81a7c9f13e9488eca0ff9cfff76aa735d4f7492909"),
        RuntimeFile("ggml-cpu-cannonlake.dll", 1_746_432, "dc89a0a55c3f8579bd446af3c74d1c7daac23654ecf0dab89ea9f8852fe6ca54"),
        RuntimeFile("ggml-cpu-cascadelake.dll", 1_715_712, "890061b161a2bf4dffe36d0f64030619b1af7c1f3f943d2bc7f2a781c052f441"),
        RuntimeFile("ggml-cpu-cooperlake.dll", 1_725_440, "4d6393ab10a64f2bb47a514f1016c6649cdd54a9c8db02acba1503a20808e290"),
        RuntimeFile("ggml-cpu-haswell.dll", 1_517_568, "33b708a05b9b79154298bcec9bebb4fc33244f3a1a43cceecbe2a88bb4e2792b"),
        RuntimeFile("ggml-cpu-icelake.dll", 1_724_416, "3c1771ccc3a918d0782d39a538d275d08b1198cb5148764e3386516d221b9158"),
        RuntimeFile("ggml-cpu-ivybridge.dll", 1_383_936, "e81f3479998a0128fb07e2c183b97adfde245e7e78840527ec98793d26a99643"),
        RuntimeFile("ggml-cpu-piledriver.dll", 1_378_816, "7c77a525fc9d298c51be29ade4d2764b20565c881b4fb4a460a4638c2a05fcc9"),
        RuntimeFile("ggml-cpu-sandybridge.dll", 1_355_264, "2ceb5a087788ccd4e26318f28a0792858821ff0531b6fd1ca4c8682753716501"),
        RuntimeFile("ggml-cpu-sapphirerapids.dll", 2_003_456, "99b078cfbc69f901a6f36a2a1bc0dda36b558c34516702c30fe24c72931d77be"),
        RuntimeFile("ggml-cpu-skylakex.dll", 1_738_240, "57bfd05ac9867df46b3181e8533ab6d807d331cd870ff86e35d77f1f5d2cef32"),
        RuntimeFile("ggml-cpu-sse42.dll", 977_408, "d7fef176140402b0c1e15fac4d08e8de385006c42911542d854ce2ab5d98c5f0"),
        RuntimeFile("ggml-cpu-x64.dll", 970_240, "a7058526e582187f45794dd0f9c55b253a63628b2b9eb692d92f68fbd55557a5"),
        RuntimeFile("ggml-cpu-zen4.dll", 1_733_632, "421b004ef126dbbb002fd88352d75080dd95cbe01f04e9753da8d67100ceaa8e"),
        RuntimeFile("ggml-cuda.dll", 225_634_304, "3b9ec875db774242ebb66e295684d0d58beac854db621846b4e8a4e3c54aee31"),
        RuntimeFile("ggml-rpc.dll", 249_344, "2d6df9328a6a582ed746324b83f5543ad30e6cde65c2f678ef2ea1e7d4148163"),
        RuntimeFile("ggml.dll", 78_848, "34e231bfd8d4be3437d26a049f495c01ba6b76cc7e22b86f35d4b27aa354245d"),
        RuntimeFile("libomp.dll", 856_064, "1e4222f195d84e7355109d778e751dfe3c085e42c947f7fe3d7853181329dd40"),
        RuntimeFile("llama-common.dll", 8_869_888, "35fe93a871fa25dc50751eaf15cb8e7069b80a5afb5b798990c14f29ef9c2692"),
        RuntimeFile("llama-server-impl.dll", 10_171_392, "8521ebcef32e7ed9244b576e32ec30b782c64b753233acb5d089753c7405041a"),
        RuntimeFile("llama-server.exe", 10_240, "76879d7c484255deead3b62537b6ef74064affb0c9fe41f0eb74215982a53378"),
        RuntimeFile("llama.dll", 4_300_288, "13266a7820f0b1ee8616629b87e29fdc7d33abeafd73d434cceaab3d970111a9"),
        RuntimeFile("mtmd.dll", 3_053_056, "70674921efc27fb82b6836e521ec2adcce104767e480963f93c3469ce61017ef"),
    ];

    private static IReadOnlyList<LlamaRuntimeFile> LegacyB13001Arm64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 34_663_536, "c5816a1b53e1eb250e49a710ea6428083fbcaf95c74bd76252906905c26074dd"),
        RuntimeFile("cublasLt64_13.dll", 343_527_536, "45cd1ea367483d0a9608a4540b01526a637073cba250dd11dd420831a838d2e3"),
        RuntimeFile("cudart64_13.dll", 607_344, "979768ea1c936965b29e22545509724230801599a34ab879b1601bab7cfb768f"),
        RuntimeFile("ggml-base.dll", 724_480, "69e8364d39c43ae50d0949096bc138e8572518abf0d280d40251111f584fd581"),
        RuntimeFile("ggml-cpu.dll", 902_144, "c0bee5880bd0c8b65cb94937920cc2f32c5893b9ba3f24b41485d905cb904cdc"),
        RuntimeFile("ggml-cuda.dll", 223_560_704, "1eb83de7f2f97be04454acdbd125b7cfdb2c675e79b84a7a8faa981f401382c8"),
        RuntimeFile("ggml-rpc.dll", 230_912, "d810cc18bcd6aeffe39151567b34bb5c1328807c612e89c750e312d70524c75e"),
        RuntimeFile("ggml.dll", 70_144, "42a0b80ead6ba11e484069fed643fe16a621761902e5f7eddd0534b459b74014"),
        RuntimeFile("libomp.dll", 786_432, "190b39fe8c05d985b1dce3fd01f35ce1327954562c4e128b1d107e5033f83d61"),
        RuntimeFile("llama-common.dll", 7_756_288, "0719e4b111b81f90ac24dcc478322713d9a2e6d7d302659bc21c7180180fdf5a"),
        RuntimeFile("llama-server-impl.dll", 9_150_464, "3d49d9e84cd3494e15f09156f6ee1b6cc7b1038e4ef46d4a7cf06445370e07d8"),
        RuntimeFile("llama-server.exe", 10_752, "dfd06746ea9dee6985c02a136e6e5a60b5eacdf536ae6b216fb1327226291416"),
        RuntimeFile("llama.dll", 3_754_496, "8fbfb16d16750919f1cdb3577724c79a99061f9d93bec1b872a48d6198c6af56"),
        RuntimeFile("mtmd.dll", 2_547_712, "8a6de02cc035f818c299f9a7586676573a6be22493a9d407daf24c620dcdb71b"),
    ];

    private static IReadOnlyList<LlamaRuntimeFile> LegacyB11320X64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 54_942_320, "1119dbca0a808e0c8850bb4221e330daf0b5ddb348d62d37b6ac533854723df9"),
        RuntimeFile("cublasLt64_13.dll", 492_752_496, "0f5bc315fef706b5626248ebd74e8a48a9e82fa2f0cad38330f5f70984913107"),
        RuntimeFile("cudart64_13.dll", 551_024, "05bfafcb97bd53b0089568a96e1e5bd6921637bd0853ff7f5342bd31a6a16890"),
        RuntimeFile("ggml-base.dll", 801_280, "777562364f0528eaadd7865faf0e6e0b17ff3904e50a18438caebc4bfd0790e3"),
        RuntimeFile("ggml-cpu-alderlake.dll", 1_431_552, "6201c30f8b96e131654d196125c659d554ba478294c0703da0b7a20a89618122"),
        RuntimeFile("ggml-cpu-cannonlake.dll", 1_657_856, "39a18866d22962cf20c604c93f877b351bd280d798d794c8e8905d03ca73c228"),
        RuntimeFile("ggml-cpu-cascadelake.dll", 1_642_496, "e74f4902fa3bd58ccdfe75c36517a33574eeabb370e18b7ca803b9ee3f0e5113"),
        RuntimeFile("ggml-cpu-cooperlake.dll", 1_643_520, "65bde4b5d95ff05523dbd3a403abbf47de569fae92708a38ebfd8abfa934a64c"),
        RuntimeFile("ggml-cpu-haswell.dll", 1_436_160, "a54e0bb576b0b17453d0db649d0f367b59aeeaab9f5e394df501891dc7437142"),
        RuntimeFile("ggml-cpu-icelake.dll", 1_649_152, "4734e2f5ad4a9003e0345d2dd785598fd8ea1af1f23408316b14aa54f2fbd855"),
        RuntimeFile("ggml-cpu-ivybridge.dll", 1_307_136, "a6bc4be1e4cec08406fddead48feafc29dc5cc2ee3d4a30367335dc0ec277b8b"),
        RuntimeFile("ggml-cpu-piledriver.dll", 1_310_208, "e86eb4d9c67a713b3a9faf7ffd430fc933d88fa993c150ba15fcc1ccc9edf334"),
        RuntimeFile("ggml-cpu-sandybridge.dll", 1_286_656, "b2a4ac1f2a4391a707b23848a10326e42d86abf6e31ab3f1aa31eac8ff1a5f0c"),
        RuntimeFile("ggml-cpu-sapphirerapids.dll", 1_920_000, "85b7c5163e8be5576e2bc87678c2a979c6d85b70be1b78317f0e7ee7324ff87e"),
        RuntimeFile("ggml-cpu-skylakex.dll", 1_651_712, "572c006b7ab4df21f35f469ff7b20b9959a97097d2edb3f1fb28ee834c4c8f2f"),
        RuntimeFile("ggml-cpu-sse42.dll", 916_480, "de669e22953f32567c0512199448fbd3259f96bd90b1d41967d42479a6d4f1be"),
        RuntimeFile("ggml-cpu-x64.dll", 908_800, "95660d872ed83b6335708dbf539d1b15ca60ea5832a0aed59e9c6d38d6ed468e"),
        RuntimeFile("ggml-cpu-zen4.dll", 1_649_664, "e75dea4fc377ffe75096cdca48cd26fc4777f4ace76c94483a2414c8c41b7b02"),
        RuntimeFile("ggml-cuda.dll", 147_597_824, "af6121ddd035db3fddb90bdc7dbbef8bfb244db522157af459b9682f0d18934e"),
        RuntimeFile("ggml-rpc.dll", 168_448, "29cd136e276a998b7d1ec43b5dd2d6d9dee837c38bbae73ffbc02e015584c740"),
        RuntimeFile("ggml.dll", 79_872, "96a162e0be5a3c798af6b31a5d21c1bd04493914e7b11ae8f9212d0bf0996e6c"),
        RuntimeFile("libomp.dll", 768_000, "a12116ba72d1d6820407cf30be23da04ce79d6bb8a71a5ee71759c5a1faa6f1c"),
        RuntimeFile("llama-common.dll", 7_891_968, "a6a87f92224a11a562f5397554119882d81b9e0038ea98cf8aa4edc34f3d6d2d"),
        RuntimeFile("llama-server-impl.dll", 8_946_688, "6dfeb749b21b6cd3f4a64d0319b75a090be3d79f222053239ac6a4527a5386ed"),
        RuntimeFile("llama-server.exe", 9_216, "96bfefe33c2cf0f1f421cae2f9e1e4a385264c8d4d731f7b08ff880edbb4f133"),
        RuntimeFile("llama.dll", 3_270_656, "cfbf1a2ac5d676ccb3c7685098877f832a90285ad21575faf5a71eefece7f759"),
        RuntimeFile("mtmd.dll", 1_794_560, "c29eacab7497aa8b18951ea2e7466c8fd8867ff49d122322a203e8d6c7a87dfa"),
    ];

    private static IReadOnlyList<LlamaRuntimeFile> LegacyB11320Arm64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 24_207_984, "49e8fa23d88ac0cbae27e200fc092b894dd55b4de5cb4293993986e29fb9b65a"),
        RuntimeFile("cublasLt64_13.dll", 193_128_560, "daf579ae36bb3c85e2340c57a1994f634e07c6f55ef70dd4cdc26695de21c752"),
        RuntimeFile("cudart64_13.dll", 606_832, "bd927ddf03823eeead7c8b261a8669d96764b89109311f4ab6accde8b7d97ec2"),
        RuntimeFile("ggml-base.dll", 664_576, "4817c34746df9b1b519d3da9140e61752c4a852a4d1e9df63dabd8ae069bd03e"),
        RuntimeFile("ggml-cpu.dll", 834_560, "2896d13bf7b05f80b0f4f1e4d1f85c19c3ebc207757117ea709a8e4dfe0914f7"),
        RuntimeFile("ggml-cuda.dll", 145_212_928, "c877fcb29338139d502065d56bf93e1bbd8b3092ddc2dd032bd47b6395b2b8b3"),
        RuntimeFile("ggml-rpc.dll", 155_648, "7b237414f5739105c41cf55cd4ad9e7c14f13ba417253d7bb3bfac961406a9cb"),
        RuntimeFile("ggml.dll", 70_656, "09f47cabdce4c7efd13b68b5f4206b276516f89e09b946460b048c7eb5d215ff"),
        RuntimeFile("libomp.dll", 764_928, "26caae17f29aaf2238f664375b663cd306d596bc9e36e780fa88356c51fe876a"),
        RuntimeFile("llama-common.dll", 6_983_680, "fca38964f724eb153bb0d35926a397cfa010142cbeb6649f63d13a64b090bfc9"),
        RuntimeFile("llama-server-impl.dll", 8_201_728, "cb751a06de6ac4fef398704c26807ff2a1740d6711d9f2ab7318ccb27d3e77f9"),
        RuntimeFile("llama-server.exe", 9_728, "67a7789b17b2ec98ca87c079bf6686da7e5b9e56d4d9d6df8c3a08d4b654b6b5"),
        RuntimeFile("llama.dll", 2_864_640, "9d18dfdd61e5f027a1763196f6c0d258c3e2307e6f4886da51679317dd779d8c"),
        RuntimeFile("mtmd.dll", 1_507_328, "d47dc5f6441efa1de3176f60da2c5da28c4da411807be6c6b8a9c054f61cb37a"),
    ];

    private static IReadOnlyList<LlamaRuntimeFile> LegacyB11026X64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 54_942_320, "1119dbca0a808e0c8850bb4221e330daf0b5ddb348d62d37b6ac533854723df9"),
        RuntimeFile("cublasLt64_13.dll", 492_752_496, "0f5bc315fef706b5626248ebd74e8a48a9e82fa2f0cad38330f5f70984913107"),
        RuntimeFile("cudart64_13.dll", 551_024, "05bfafcb97bd53b0089568a96e1e5bd6921637bd0853ff7f5342bd31a6a16890"),
        RuntimeFile("ggml-base.dll", 796_672, "9591ebfaf72ef7c2e75a432cf01ba6bed0d5456da7b90309936fe09e0500ba68"),
        RuntimeFile("ggml-cpu-alderlake.dll", 1_231_360, "0969dbeed91f774458515a8fd921726f5942f5137ec5a5997a0880d3f02a038e"),
        RuntimeFile("ggml-cpu-cannonlake.dll", 1_449_984, "2836bd703fff44f0eeb9941ef18969bba98f13122e2024d4a8bc15a85fae42e0"),
        RuntimeFile("ggml-cpu-cascadelake.dll", 1_435_136, "6725778107d185f4e05f2d3f8d659fcd4542afb009818ac3be203008031e3450"),
        RuntimeFile("ggml-cpu-cooperlake.dll", 1_435_648, "53840f9263acb66a9ca3bb622519b278137d78f39222e8f605d5434bb612c463"),
        RuntimeFile("ggml-cpu-haswell.dll", 1_236_992, "f0ba6f9a021844633d9f6ad698611a0feb1edcdf53314d6caaaa4e471198388b"),
        RuntimeFile("ggml-cpu-icelake.dll", 1_441_792, "33eb7a600f3e8b8f3a6f7247514811f5be2ee7ab1c633c0c0f122203e53b7e43"),
        RuntimeFile("ggml-cpu-ivybridge.dll", 1_128_448, "7ac1bfb78ace2334434f53b83e77efa04f674645747629580b256d8c7e13f8ba"),
        RuntimeFile("ggml-cpu-piledriver.dll", 1_132_544, "dc110e4efce523b2e8546902978feb5d55827183e8ac5bcf30406f8ca6ab5923"),
        RuntimeFile("ggml-cpu-sandybridge.dll", 1_108_992, "955481a44165fc4e88e01d8ebf77136b6221416e199e43bfab5fde803010f69c"),
        RuntimeFile("ggml-cpu-sapphirerapids.dll", 1_712_640, "e1bc4661f5ccc88d453ab1ca6de03bad76e146c552617c1a958012d50fc24bc0"),
        RuntimeFile("ggml-cpu-skylakex.dll", 1_443_328, "8d307a16b28688dcd482d6d5936483a6ef73e2f48eb44b411dee551d94f9d4d8"),
        RuntimeFile("ggml-cpu-sse42.dll", 933_376, "893ed3a1a926ffa701e0f60cc24a44b15806bba55ac5f3436b2cf38e9d03e4f4"),
        RuntimeFile("ggml-cpu-x64.dll", 925_184, "388d4169ff64fea07a2c05957514ab9de772bd59c3a4aed520cdc68eeb88395b"),
        RuntimeFile("ggml-cpu-zen4.dll", 1_442_304, "455347a1c14ae54e46aaa502b8e5190aedebc5f7f86fbaef3961a20eb48a7bde"),
        RuntimeFile("ggml-cuda.dll", 145_156_096, "f9301c1aa3c6b0ccf79909ab79e167aaf253d63518325381ce50ec3b60ed853e"),
        RuntimeFile("ggml-rpc.dll", 168_448, "64b0b9eb3fa10fbe254305797fbf8608ef0ec669e14a19ea9ced9891ddd2f42a"),
        RuntimeFile("ggml.dll", 79_872, "5b8379cdff3fb1696f792ac15752efc4403211eeeb1ed5807d081689559d72f5"),
        RuntimeFile("libomp.dll", 768_000, "a12116ba72d1d6820407cf30be23da04ce79d6bb8a71a5ee71759c5a1faa6f1c"),
        RuntimeFile("llama-common.dll", 7_775_744, "aa4670c731d4716d3f4e24035ed44b5b16a0137fd25e258d52c9a0fe0d88e931"),
        RuntimeFile("llama-server-impl.dll", 8_904_704, "2f3c6bed1270f77d74650c4124229a48e5248c39971da00b1a6fafc29fe77ae0"),
        RuntimeFile("llama-server.exe", 9_216, "bfb73ca63cbac5835681d8a489d22617995c85d4ca93ee36e2fd36508c96646d"),
        RuntimeFile("llama.dll", 3_167_232, "520e77d1e72831ef27ae892553087b85a76fe54052aba20493cc6358c51590d7"),
        RuntimeFile("mtmd.dll", 1_772_032, "131d3ddce28051fd48ca07a0fa9128fb35996631afa516e43ecc5094b7aa402f"),
    ];

    private static IReadOnlyList<LlamaRuntimeFile> LegacyB11026Arm64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 24_207_984, "49e8fa23d88ac0cbae27e200fc092b894dd55b4de5cb4293993986e29fb9b65a"),
        RuntimeFile("cublasLt64_13.dll", 193_128_560, "daf579ae36bb3c85e2340c57a1994f634e07c6f55ef70dd4cdc26695de21c752"),
        RuntimeFile("cudart64_13.dll", 606_832, "bd927ddf03823eeead7c8b261a8669d96764b89109311f4ab6accde8b7d97ec2"),
        RuntimeFile("ggml-base.dll", 660_992, "b1d5638d0ef6c85bee3260a8f1b73ee1ad7c9ca7af8f8da9781401a87c7eaa90"),
        RuntimeFile("ggml-cpu.dll", 842_240, "58cb47330f127ac91292f38f34ad43159d0810bfbe607c9d3171f9bf37cdb872"),
        RuntimeFile("ggml-cuda.dll", 142_825_984, "2eccae00ceb715b3e80a9fe35a17215cd6e89461b20babeca4733efaf7cb404c"),
        RuntimeFile("ggml-rpc.dll", 155_648, "9ab1462ea0e6dcb9f7c419b5de6521d14c35b1ce5d5c747aa53fd948f4b42565"),
        RuntimeFile("ggml.dll", 70_656, "ac57ba4b185be40f73e7812964ffc4cdc0baed991d819de0dfa87efaabeff597"),
        RuntimeFile("libomp.dll", 764_928, "26caae17f29aaf2238f664375b663cd306d596bc9e36e780fa88356c51fe876a"),
        RuntimeFile("llama-common.dll", 6_897_152, "be077fc2a2dbc381ccf60d5064c482705e8b22338444687d2ee3e7fe90c8146e"),
        RuntimeFile("llama-server-impl.dll", 8_159_232, "86d2a84bbb5ab58fddba842865317aab996fe731ac97ec334b54d556d04ffa90"),
        RuntimeFile("llama-server.exe", 9_728, "6971517a6fb336d3bafccc7e2bef83e2d9a37e6bb73773e5ce174b9a6b0b8d83"),
        RuntimeFile("llama.dll", 2_775_040, "e50d26edb2e174f65156b46bb00c5d69c824cae5582a5b18eb3df7bf9b65afb3"),
        RuntimeFile("mtmd.dll", 1_486_336, "b202b9b04b386570c772c06ec643736f63c0e5ff128dad1a085fc46c1e9b68b7"),
    ];

    private static LlamaRuntimeFile RuntimeFile(string fileName, long sizeBytes, string sha256) =>
        new(fileName, sizeBytes, new Sha256Digest(sha256));

    private static PinnedArtifact RuntimeArtifact(
        string id,
        ArtifactRole role,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            role,
            Source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);

    private static PinnedArtifact LegacyB13001Artifact(
        string id,
        ArtifactRole role,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            role,
            LegacyB13001Source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);

    private static PinnedArtifact LegacyB11320Artifact(
        string id,
        ArtifactRole role,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            role,
            LegacyB11320Source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);

    private static PinnedArtifact LegacyB11026Artifact(
        string id,
        ArtifactRole role,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            role,
            LegacyB11026Source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);

    private static PinnedArtifact LegacyB10655Artifact(
        string id,
        ArtifactRole role,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            role,
            LegacyB10655Source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);
}
