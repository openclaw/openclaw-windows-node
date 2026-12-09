// <summary>
// Pins the llama.cpp runtime family that serves Inkling 2 Mini. Inkling needs the upstream
// `inkling2_loop` architecture, which the stable runtime of the other catalog models predates,
// so it gets its own family and every existing model keeps its own pinned runtime untouched.
// This is the first cataloged runtime built against CUDA 13.5; see
// LlamaRuntimeVariant.RequiresDriverCudaMinorVersion for the driver gate that comes with it.
// Usage:
//   LlamaRuntimeVariant? runtime = LlamaRuntimeCatalog.Find(architecture, LlamaRuntimeCatalog.Inkling2RuntimeFamily);
//   LlamaRuntimeVariant? installed = LlamaRuntimeCatalog.FindInstalled(receipt.RuntimeId);
// </summary>

using System.Runtime.InteropServices;

namespace OpenClaw.Shared.Inference.Catalog;

public static partial class LlamaRuntimeCatalog
{
    public const string Inkling2RuntimeFamily = "inkling2-loop";
    // First official release carrying the Inkling fixes (llama.cpp #33060, #33186).
    public const string Inkling2ReleaseTag = "b12957";
    public const string Inkling2ReleaseCommitSha = "c1d374661d60cfe7c5902daa29324c1c70aa4b1a";
    public const string Inkling2X64RuntimeId = "inkling2-b12957-cuda13.5-x64";
    public const string Inkling2Arm64RuntimeId = "inkling2-b12957-cuda13.5-arm64";

    // Upstream publishes no CUDA 13.4 Windows build after b12588, so this family
    // needs a driver that reports CUDA 13.5 or newer.
    private static readonly Version s_inkling2CudaVersion = new(13, 5);

    private static readonly GitHubReleaseSource s_inkling2Source = new(
        "ggml-org/llama.cpp",
        Inkling2ReleaseTag,
        Inkling2ReleaseCommitSha);

    private static readonly LlamaRuntimeVariant s_inkling2X64 = Inkling2Variant(
        Inkling2X64RuntimeId,
        Architecture.X64,
        Inkling2Artifact(
            "llama-inkling2-b12957-cuda13.5-x64",
            ArtifactRole.RuntimeBinary,
            "llama-b12957-bin-win-cuda-13.5-x64.zip",
            234_760_892,
            "665cc5deb6500034c18b050c04b0bffca6f3d1619afa6515d503459ed3540d1a"),
        Inkling2Artifact(
            "cudart-inkling2-b12957-cuda13.5-x64",
            ArtifactRole.RuntimeDependency,
            "cudart-llama-bin-win-cuda-13.5-x64.zip",
            426_314_199,
            "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba"),
        Inkling2X64RuntimeFiles());

    private static readonly LlamaRuntimeVariant s_inkling2Arm64 = Inkling2Variant(
        Inkling2Arm64RuntimeId,
        Architecture.Arm64,
        Inkling2Artifact(
            "llama-inkling2-b12957-cuda13.5-arm64",
            ArtifactRole.RuntimeBinary,
            "llama-b12957-bin-win-cuda-13.5-arm64.zip",
            221_884_232,
            "c87230437d5f0583215be5913865dddd6e599fddecab8011de3305ca342928d2"),
        Inkling2Artifact(
            "cudart-inkling2-b12957-cuda13.5-arm64",
            ArtifactRole.RuntimeDependency,
            "cudart-llama-bin-win-cuda-13.5-arm64.zip",
            278_821_062,
            "f89e7b2457f627d052dd99f42205ddfd01964454809754cdc649cffc74320dca"),
        Inkling2Arm64RuntimeFiles());

    /// <summary>The Inkling 2 runtime for an architecture: x64 for discrete GPUs, ARM64 for RTX Spark.</summary>
    private static LlamaRuntimeVariant? FindInkling2(Architecture architecture) => architecture switch
    {
        Architecture.X64 => s_inkling2X64,
        Architecture.Arm64 => s_inkling2Arm64,
        _ => null,
    };

    private static LlamaRuntimeVariant? FindInstalledInkling2(string id) =>
        string.Equals(s_inkling2X64.Id, id, StringComparison.Ordinal) ? s_inkling2X64
        : string.Equals(s_inkling2Arm64.Id, id, StringComparison.Ordinal) ? s_inkling2Arm64
        : null;

    private static LlamaRuntimeVariant Inkling2Variant(
        string id,
        Architecture architecture,
        PinnedArtifact runtimeBinary,
        PinnedArtifact runtimeDependency,
        IReadOnlyList<LlamaRuntimeFile> requiredFiles) =>
        new(
            id,
            architecture,
            s_inkling2CudaVersion,
            Array.AsReadOnly(new[] { runtimeBinary, runtimeDependency }),
            releaseTag: Inkling2ReleaseTag,
            requiredFiles: requiredFiles,
            family: Inkling2RuntimeFamily,
            requiresDriverCudaMinorVersion: true);

    private static PinnedArtifact Inkling2Artifact(
        string id,
        ArtifactRole role,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            role,
            s_inkling2Source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);

    // Sizes and digests of the files llama-server loads, hashed from the two pinned
    // b12957 archives above (CUDA runtime archive first, then the llama.cpp archive).
    private static IReadOnlyList<LlamaRuntimeFile> Inkling2X64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 55_212_656, "db5a1d5a0ed0ef126e005fc7449d3584353aaeb8739a18d716fe74be1254a3da"),
        RuntimeFile("cublasLt64_13.dll", 499_102_832, "ca478e1ea932f883ef4fc284f8f33d910079df4e77f9a2ec38d9b4387795f96f"),
        RuntimeFile("cudart64_13.dll", 551_024, "16ab35d8150b6105b7e49da264d360db4ece090157ad48d226c1dc7254136008"),
        RuntimeFile("ggml-base.dll", 856_064, "d47f9e2eca47d184bd07e57ae84082c073825b7798f62eb1a0395ed94de138d0"),
        RuntimeFile("ggml-cpu-alderlake.dll", 1_510_912, "1c41839560764fa0429f3af907f4b66b76de2fd6719142ecdd9bced5953337cd"),
        RuntimeFile("ggml-cpu-cannonlake.dll", 1_746_432, "65011b72feee7c64ca4887f6327826974ec287ee22a9fd60e1de611891105202"),
        RuntimeFile("ggml-cpu-cascadelake.dll", 1_715_712, "04b2f39fadefd6f7e8e49625c45d8a17d8c600b9f91a6dbc14796f12c0db0828"),
        RuntimeFile("ggml-cpu-cooperlake.dll", 1_725_440, "c4954b5d302f3d0df22587120e788e4bad033480655047dbf311614f79bbf0c1"),
        RuntimeFile("ggml-cpu-haswell.dll", 1_517_568, "e26366667847f2b35be8d323fac45a993f7f9394a3851421e12c549ec86c8fa2"),
        RuntimeFile("ggml-cpu-icelake.dll", 1_724_416, "34dc300bebbb5b0a01aa3f4ccb671ac81d7c172c82e64288110ce811add771c0"),
        RuntimeFile("ggml-cpu-ivybridge.dll", 1_383_936, "0606a9a3bc202285eddcecf300010ab639b308a2998353bbbdb39fbf89178dc1"),
        RuntimeFile("ggml-cpu-piledriver.dll", 1_378_816, "8b3479138cd042d33ad3b05d3ad03a4bf093ce0d536a4f49d1b9e1cfae28d11a"),
        RuntimeFile("ggml-cpu-sandybridge.dll", 1_355_264, "4be2f6eccef6342837535a7d10cd71880404ffa2aa5de30308d43c014c640f46"),
        RuntimeFile("ggml-cpu-sapphirerapids.dll", 2_003_456, "0f1179b66db178bd74a092902f6b93f685979b512869bfee67c09eb792871a95"),
        RuntimeFile("ggml-cpu-skylakex.dll", 1_738_240, "66ddc021a29c3adb4e49451142b9cc90bb34534659a7e58801af0a4e79ef03e4"),
        RuntimeFile("ggml-cpu-sse42.dll", 977_408, "ec86ef6c73ea9fbcfcfc5765ec2d8aff534752bd27ac8bc4a5760fdfb954d9fe"),
        RuntimeFile("ggml-cpu-x64.dll", 970_240, "fdde31494fc8b5e6c340b5cf8c2c4fa43f676e932a73f27d2640716c2f93d0ec"),
        RuntimeFile("ggml-cpu-zen4.dll", 1_733_632, "275702e72c50b6d1cf67992f2961e934da2d76ab0b0e6fc0dcfe40548a2c115d"),
        RuntimeFile("ggml-cuda.dll", 225_604_096, "5c0f600194d190ea45f3c6a5b274805224eec2be448b5ff6f2d457e2130139fe"),
        RuntimeFile("ggml-rpc.dll", 248_832, "e1b449a092eb5b6e024bf37b2dcb126d19f40b053216966a3c104072e1412723"),
        RuntimeFile("ggml.dll", 78_848, "62df4be0a87a14fa63a472e129231cb859cb225667452ec984f06525ddb82a7c"),
        RuntimeFile("libomp.dll", 856_064, "1e4222f195d84e7355109d778e751dfe3c085e42c947f7fe3d7853181329dd40"),
        RuntimeFile("llama-common.dll", 8_854_528, "d622c257156d217ecebdb0d6c0213d41fd1d172e91ab93fdc9b2e5c0fcbfcbac"),
        RuntimeFile("llama-server-impl.dll", 10_151_936, "91e8b37a2b9acce8700e9804aa4d0dd96e4de614ea2d7ea50550a2634ed942e7"),
        RuntimeFile("llama-server.exe", 10_240, "677d6bfc41a0114208116a3e06a0b74291979f38281b2f50a4e1a54c88149a80"),
        RuntimeFile("llama.dll", 4_300_288, "6c121502108cb59d50ee60dfb95be6c52a589e95a421785c1f8898b970dc17cd"),
        RuntimeFile("mtmd.dll", 3_053_568, "f5c1ddb532db53021881dbaa696792449388b45b746b90a2195c9e84c893cada"),
    ];

    private static IReadOnlyList<LlamaRuntimeFile> Inkling2Arm64RuntimeFiles() =>
    [
        RuntimeFile("cublas64_13.dll", 34_663_536, "c5816a1b53e1eb250e49a710ea6428083fbcaf95c74bd76252906905c26074dd"),
        RuntimeFile("cublasLt64_13.dll", 343_527_536, "45cd1ea367483d0a9608a4540b01526a637073cba250dd11dd420831a838d2e3"),
        RuntimeFile("cudart64_13.dll", 607_344, "979768ea1c936965b29e22545509724230801599a34ab879b1601bab7cfb768f"),
        RuntimeFile("ggml-base.dll", 724_480, "a3741351f48c241381bee1c29feceba7c97afb65384413399f4d18f32d446187"),
        RuntimeFile("ggml-cpu.dll", 902_144, "a65ed0e736dd171b7f5e288cb42aa8269d927e43327af02679f7e2570be7f07f"),
        RuntimeFile("ggml-cuda.dll", 223_533_056, "2638943ac2b199f700d4dd7e32764a18a27efd2836b2e09d7090f0105f49729d"),
        RuntimeFile("ggml-rpc.dll", 230_400, "510727d5cd5846fbab829762854f68a9887eb520b36eca096a7f3e379f693f69"),
        RuntimeFile("ggml.dll", 70_144, "454e95de6d0c75e6b239599221d13d466a4bb9c0ef5af95327dd80e7e6e2604c"),
        RuntimeFile("libomp.dll", 786_432, "190b39fe8c05d985b1dce3fd01f35ce1327954562c4e128b1d107e5033f83d61"),
        RuntimeFile("llama-common.dll", 7_744_000, "75f1050bc7125856736765fb9c0a7fbe7205d0e55443fd1b9875ab47224731e0"),
        RuntimeFile("llama-server-impl.dll", 9_134_592, "ca5575bdb84008afcbd0e1c28d133216b08e64e937f9de2fbef988e98f03bf7c"),
        RuntimeFile("llama-server.exe", 10_752, "6c154f42c09099cbdc28a8e9b0c126c227131374aec0253a74fb65e9f985d240"),
        RuntimeFile("llama.dll", 3_754_496, "cb278ee97d9949fad5b9de948d4cfc697e6a3f1cfad91fe5d632260c9cfe28f3"),
        RuntimeFile("mtmd.dll", 2_547_712, "7b3d6ced219fbf9a8caef4db61b679d2c79a7d30a29104337ff4c2301ae57ccd"),
    ];
}
