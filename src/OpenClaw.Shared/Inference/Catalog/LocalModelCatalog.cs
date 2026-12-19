// <summary>
// Owns the immutable, pinned model recipes and launch profiles offered by Local AI. Fresh selection
// uses current entries only, while receipt validation may resolve legacy pins without re-offering them.
// Usage:
//   LocalModelInfo? model = LocalModelCatalog.Find(modelId);
//   var profiles = LocalModelCatalog.GetProfiles(model!);
//   long bytes = LocalModelCatalog.TotalDownloadSizeBytes(model!);
// </summary>

using System.Collections.Immutable;
using System.Collections.ObjectModel;

namespace OpenClaw.Shared.Inference.Catalog;

/// <summary>Key/value cache storage precision passed to llama-server.</summary>
public enum KvCachePrecision
{
    F16 = 0,
    Q8_0 = 1,
}

/// <summary>Speculative decoding implementation used by a model recipe.</summary>
public enum SpeculativeDecodingMode
{
    DraftMtp = 0,
    /// <summary>No speculative decoding; the target model runs standalone.</summary>
    None = 1,
    /// <summary>Draft-flash decoding using a separate, independently pinned draft checkpoint.</summary>
    DraftDFlash = 2,
}

/// <summary>Sampling values recommended for the model's thinking mode.</summary>
public sealed record ModelSamplingPreset(
    double Temperature,
    int TopK,
    double TopP,
    double MinP,
    double RepetitionPenalty,
    double PresencePenalty);

/// <summary>Model-owned llama-server settings that affect capacity or output behavior.</summary>
public sealed record LocalModelRunRecipe
{
    public LocalModelRunRecipe(
        int batchTokens,
        int microBatchTokens,
        int parallelRequests,
        int fullAttentionLayerCount,
        int keyValueHeadCount,
        int keyValueHeadDimension,
        bool flashAttention,
        bool offloadAllLayers,
        SpeculativeDecodingMode speculativeDecoding,
        int speculativeDraftMaxTokens,
        ModelSamplingPreset sampling,
        PinnedArtifact? draftWeights = null,
        int draftAttentionLayerCount = 1,
        int? promptCacheMiB = null,
        int? maximumContextCheckpoints = null,
        int? draftGpuLayers = null,
        PinnedArtifact? visionProjector = null,
        long perLayerEmbeddingBytes = 0,
        bool backendSampling = false,
        int? imageMaxTokens = null)
    {
        if (speculativeDecoding == SpeculativeDecodingMode.DraftDFlash && draftWeights is null)
            throw new ArgumentException("Draft-flash decoding requires a pinned draft checkpoint.", nameof(draftWeights));
        if (speculativeDecoding == SpeculativeDecodingMode.None && draftWeights is not null)
            throw new ArgumentException("A recipe without speculative decoding cannot pin a draft checkpoint.", nameof(draftWeights));
        if (batchTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchTokens));
        if (microBatchTokens <= 0 || microBatchTokens > batchTokens)
            throw new ArgumentOutOfRangeException(nameof(microBatchTokens));
        if (parallelRequests <= 0)
            throw new ArgumentOutOfRangeException(nameof(parallelRequests));
        if (fullAttentionLayerCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(fullAttentionLayerCount));
        if (keyValueHeadCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(keyValueHeadCount));
        if (keyValueHeadDimension <= 0)
            throw new ArgumentOutOfRangeException(nameof(keyValueHeadDimension));
        if (speculativeDraftMaxTokens < 0 ||
            (speculativeDraftMaxTokens == 0 && speculativeDecoding != SpeculativeDecodingMode.None))
            throw new ArgumentOutOfRangeException(nameof(speculativeDraftMaxTokens));
        if (draftAttentionLayerCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(draftAttentionLayerCount));
        if (promptCacheMiB is < 0)
            throw new ArgumentOutOfRangeException(nameof(promptCacheMiB));
        if (maximumContextCheckpoints is < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumContextCheckpoints));
        if (draftGpuLayers is < 0)
            throw new ArgumentOutOfRangeException(nameof(draftGpuLayers));
        if (perLayerEmbeddingBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(perLayerEmbeddingBytes));
        if (draftGpuLayers.HasValue && speculativeDecoding != SpeculativeDecodingMode.DraftDFlash)
            throw new ArgumentException("Separate draft GPU layers require draft-flash decoding.", nameof(draftGpuLayers));
        if (imageMaxTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(imageMaxTokens));
        if (imageMaxTokens.HasValue && visionProjector is null)
            throw new ArgumentException("An image token limit requires a vision projector.", nameof(imageMaxTokens));
        ArgumentNullException.ThrowIfNull(sampling);

        BatchTokens = batchTokens;
        MicroBatchTokens = microBatchTokens;
        ParallelRequests = parallelRequests;
        FullAttentionLayerCount = fullAttentionLayerCount;
        KeyValueHeadCount = keyValueHeadCount;
        KeyValueHeadDimension = keyValueHeadDimension;
        FlashAttention = flashAttention;
        OffloadAllLayers = offloadAllLayers;
        SpeculativeDecoding = speculativeDecoding;
        SpeculativeDraftMaxTokens = speculativeDraftMaxTokens;
        Sampling = sampling;
        DraftWeights = draftWeights;
        DraftAttentionLayerCount = draftAttentionLayerCount;
        PromptCacheMiB = promptCacheMiB;
        MaximumContextCheckpoints = maximumContextCheckpoints;
        DraftGpuLayers = draftGpuLayers;
        VisionProjector = visionProjector;
        PerLayerEmbeddingBytes = perLayerEmbeddingBytes;
        BackendSampling = backendSampling;
        ImageMaxTokens = imageMaxTokens;
    }

    public int BatchTokens { get; }
    public int MicroBatchTokens { get; }
    public int ParallelRequests { get; }
    public int FullAttentionLayerCount { get; }
    public int KeyValueHeadCount { get; }
    public int KeyValueHeadDimension { get; }
    public bool FlashAttention { get; }
    public bool OffloadAllLayers { get; }
    public SpeculativeDecodingMode SpeculativeDecoding { get; }
    public int SpeculativeDraftMaxTokens { get; }
    public ModelSamplingPreset Sampling { get; }
    /// <summary>
    /// The independently pinned draft checkpoint: the drafter for <see cref="SpeculativeDecodingMode.DraftDFlash"/>,
    /// or an MTP head shipped as its own file. Null when the MTP head is embedded in the target weights.
    /// </summary>
    public PinnedArtifact? DraftWeights { get; }
    /// <summary>Attention layers in the drafter, using the target's KV head geometry.</summary>
    public int DraftAttentionLayerCount { get; }
    /// <summary>Saved-prompt RAM budget in MiB. Zero disables it; null keeps the runtime default.</summary>
    public int? PromptCacheMiB { get; }
    /// <summary>Maximum serialized context checkpoints per slot, or null for the runtime default.</summary>
    public int? MaximumContextCheckpoints { get; }
    /// <summary>GPU layers for a separate DFlash drafter, or null for the runtime default.</summary>
    public int? DraftGpuLayers { get; }
    /// <summary>The independently pinned multimodal projector (mmproj) that lets the model read images, or null for text-only recipes.</summary>
    public PinnedArtifact? VisionProjector { get; }
    /// <summary>
    /// Size of the per-layer (n-gram) embedding table that llama-server reads from disk on
    /// demand instead of keeping resident, or zero when the model has none. These bytes are
    /// downloaded but never occupy GPU memory.
    /// </summary>
    public long PerLayerEmbeddingBytes { get; }
    /// <summary>True to sample the target model in the backend (llama-server <c>--backend-sampling</c>).</summary>
    public bool BackendSampling { get; }
    /// <summary>Maximum tokens one image may take, or null for the value the projector declares.</summary>
    public int? ImageMaxTokens { get; }
}

/// <summary>The reasoning effort vocabulary verified for a managed model template.</summary>
public enum LocalModelReasoningProfile { Unspecified, Qwen38, QwenOnOff, Qwen4 }

/// <summary>A downloadable GGUF model and its deterministic llama-server recipe.</summary>
public sealed record LocalModelInfo(
    string Id,
    string DisplayName,
    string Family,
    string Quantization,
    PinnedArtifact Weights,
    LocalModelRunRecipe Recipe,
    bool IsDefault,
    bool IsExplicitAlternative,
    bool SupportsVision,
    int RecommendationPriority = 0,
    string RuntimeFamily = "llama.cpp",
    long MinimumSystemMemoryBytes = 0,
    long MinimumFreeDiskBytes = 0,
    LocalCustomModelRecipe? CustomRecipe = null,
    LocalModelReasoningProfile ReasoningProfile = LocalModelReasoningProfile.Unspecified)
{
    /// <summary>
    /// The remaining files of a split GGUF (split 2 onward), in order. llama-server finds
    /// them next to <see cref="Weights"/> by name, so they must share its source and directory.
    /// </summary>
    public ImmutableArray<PinnedArtifact> WeightShards { get; init; } = [];
}

/// <summary>The capacity-sensitive settings selected for one model launch.</summary>
public sealed record LocalInferenceRunProfile
{
    public LocalInferenceRunProfile(
        string id,
        int contextTokens,
        KvCachePrecision keyCachePrecision,
        KvCachePrecision valueCachePrecision,
        KvCachePrecision draftKeyCachePrecision,
        KvCachePrecision draftValueCachePrecision,
        long runtimeWorkspaceBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (contextTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(contextTokens));
        if (runtimeWorkspaceBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(runtimeWorkspaceBytes));

        Id = id;
        ContextTokens = contextTokens;
        KeyCachePrecision = keyCachePrecision;
        ValueCachePrecision = valueCachePrecision;
        DraftKeyCachePrecision = draftKeyCachePrecision;
        DraftValueCachePrecision = draftValueCachePrecision;
        RuntimeWorkspaceBytes = runtimeWorkspaceBytes;
    }

    public string Id { get; }
    public int ContextTokens { get; }
    public KvCachePrecision KeyCachePrecision { get; }
    public KvCachePrecision ValueCachePrecision { get; }
    public KvCachePrecision DraftKeyCachePrecision { get; }
    public KvCachePrecision DraftValueCachePrecision { get; }
    public long RuntimeWorkspaceBytes { get; }

    /// <summary>Batch size for this profile, or null to use the model recipe's.</summary>
    public int? BatchTokens { get; init; }

    /// <summary>Micro-batch size for this profile, or null to use the model recipe's.</summary>
    public int? MicroBatchTokens { get; init; }
}

/// <summary>
/// Provides pinned Local AI models, profiles, and receipt-aware lookup helpers.
/// </summary>
public static partial class LocalModelCatalog
{
    public const string Bonsai2ModelId = "bonsai-2-27b-ptq1-0";
    public const string NemotronBoltModelId = "nemotron-3.5-bolt-74b-a9b-24gb";
    public const string Qwen38_27BModelId = "qwen3.8-27b-mtp-ud-q4-k-m";
    public const string Qwen4_35BModelId = "qwen4-35b-a3b-mtp-q4-k-m";
    internal const string LegacyQwen4ModelId = "qwen4-35b-a3b-mtp-ud-q4-k-s";
    /// <summary>
    /// NVIDIA's Qwen4 recipe for 24 GB GPUs: unsloth's UD-IQ4_XS weights with Q8_0 KV. An
    /// option where <see cref="Qwen4_35BModelId"/> does not fit, never the default.
    /// </summary>
    public const string Qwen4_35B_Iq4XsModelId = "qwen4-35b-a3b-mtp-ud-iq4-xs";
    /// <summary>
    /// NVIDIA's Qwen4 recipe for the RTX PRO 6000: unsloth's UD-Q4_K_M weights at the model's
    /// full trained context. The default wherever that context fits in GPU memory, and
    /// listed only there.
    /// </summary>
    public const string Qwen4_35B_UnslothModelId = "qwen4-35b-a3b-mtp-ud-q4-k-m";
    /// <summary>Qwen4's trained context (1,048,576 tokens), which the 96 GB recipe runs.</summary>
    public const int Qwen4TrainedContextTokens = 1_048_576;
    public const string Qwen35BModelId = "qwen3.6-35b-a3b-mtp-q4-k-m";
    public const string Qwen27BModelId = "qwen3.6-27b-mtp-q4-k-m";
    /// <summary>
    /// Retired from new installs. Retained only so an already-installed managed
    /// Qwen3.5 9B receipt keeps resolving and launching across upgrade.
    /// </summary>
    public const string Qwen9BModelId = "qwen3.5-9b-mtp-q4-k-m";
    /// <summary>
    /// Former RTX Spark 48GB-SKU recipe, now replaced there by <see cref="Qwen4_35BModelId"/>.
    /// Never offered on the generic dGPU path.
    /// </summary>
    public const string Qwen35B_Q4KSModelId = "qwen3.6-35b-a3b-mtp-ud-q4-k-s";
    /// <summary>
    /// Retired from new installs: the 2026-09-30 recipe set replaced this quantization
    /// with <see cref="Qwen35B_Q4KSModelId"/>. Retained only so an already-installed
    /// managed receipt keeps resolving and launching across upgrade.
    /// </summary>
    public const string Qwen35B_IQ4XSModelId = "qwen3.6-35b-a3b-mtp-ud-iq4-xs";
    /// <summary>
    /// Former RTX Spark 128GB-SKU recipe, now replaced there by <see cref="Qwen4_35BModelId"/>.
    /// Never offered on the generic dGPU path.
    /// </summary>
    public const string Qwen38_27B_DFlashModelId = "qwen3.8-27b-dflash-ud-q4-k-m";
    public const int NativeContextTokens = 262_144;
    public const int IntermediateContextTokens = 196_608;
    public const int ReducedContextTokens = 131_072;
    public const int MinimumContextTokens = 65_536;
    /// <summary>The 24 GB Qwen4 recipe's context (93,184 tokens); see <see cref="Qwen4_35B_Iq4XsModelId"/>.</summary>
    public const int Qwen4Iq4XsContextTokens = 93_184;
    /// <summary>
    /// Qwen4 Q4_K_M's context on a 64 GB or larger RTX Spark (763,904 tokens), from NVIDIA's
    /// RTX Spark recipe; see <see cref="GetRtxSparkProfiles"/>.
    /// </summary>
    public const int Qwen4RtxSparkContextTokens = 763_904;
    /// <summary>RTX Spark 48GB-SKU context tier (98,304 tokens); see <see cref="Qwen35B_Q4KSModelId"/>.</summary>
    public const int RtxSpark48GbContextTokens = 98_304;

    // Measured-conservative allowances for compute buffers, recurrent state,
    // CUDA graphs, allocator alignment, and miscellaneous backend allocations.
    // These buffers shrink with context size; the tiers retain at least about
    // 0.5 GiB of guard over the corresponding RTX 5090 peak measurements.
    public const long RuntimeWorkspaceReserveBytes = 8L * 1024 * 1024 * 1024;
    public const long IntermediateContextWorkspaceReserveBytes = 7L * 1024 * 1024 * 1024;
    public const long ReducedContextWorkspaceReserveBytes = 5L * 1024 * 1024 * 1024;
    public const long MinimumContextWorkspaceReserveBytes = 4L * 1024 * 1024 * 1024;

    private static readonly HuggingFaceRevisionSource s_qwen38_27BSource = new(
        "unsloth/Qwen3.8-27B-GGUF",
        "313447f257f7ebde0b968e4778feef774546ed81");

    private static readonly HuggingFaceRevisionSource s_qwen4_35BSource = new(
        "ggml-org/Qwen4-35B-A3B-GGUF",
        "a13293c9b6e09d4a3d767b3f5cad8e0b8491eb11");

    private static readonly HuggingFaceRevisionSource s_legacyQwen4Source = new(
        "unsloth/Qwen4-35B-A3B-GGUF",
        "85a51187d937d87d799be9a10fa30732ee31432c");

    private static readonly HuggingFaceRevisionSource s_qwen4_35BUnslothSource = new(
        "unsloth/Qwen4-35B-A3B-GGUF",
        "3260a77d6f04ad2a5b227b1915b6a1d148140fad");

    private const string Qwen4_35BEarlierDraftFileName = "mtp-Qwen4-35B-A3B-Q8_0.gguf";

    // Qwen4 as v2026.12.11 to v2026.12.14 installed it, with the Q8_0 MTP head. Existing
    // receipts keep that head until the model is reinstalled; it is never offered for a
    // fresh install. Remove it once those releases are no longer supported.
    private static readonly LocalModelInfo s_earlierDraftQwen4_35B = CreateQwen4_35B(earlierDraft: true);

    private static readonly HuggingFaceRevisionSource s_qwen35BSource = new(
        "unsloth/Qwen3.6-35B-A3B-MTP-GGUF",
        "5bc3e238d916f48a861bac2f8a1990a0e9b7e98d");

    private static readonly HuggingFaceRevisionSource s_qwen27BSource = new(
        "unsloth/Qwen3.6-27B-MTP-GGUF",
        "5cb35eb3dcbf52dbce5f87dbc64df6aaffadcace");

    private static readonly HuggingFaceRevisionSource s_qwen9BSource = new(
        "unsloth/Qwen3.5-9B-MTP-GGUF",
        "9716a636ee4bddc3fed678220b7a33dd2a4160ae");

    private static readonly HuggingFaceRevisionSource s_qwen38_27BDFlashDraftSource = new(
        "z-lab/Qwen3.8-27B-DFlash2-GGUF",
        "2d9571f8ce46e151f61c6499c99dee6079e1d610");

    private static readonly ReadOnlyCollection<LocalModelInfo> s_models = Array.AsReadOnly(
        new[]
        {
            new LocalModelInfo(
                Qwen38_27BModelId,
                "Qwen3.8 27B (UD-Q4_K_M)",
                "Qwen3.8",
                "UD-Q4_K_M",
                ModelArtifact(
                    Qwen38_27BModelId,
                    s_qwen38_27BSource,
                    "Qwen3.8-27B-UD-Q4_K_M.gguf",
                    16_464_440_224,
                    "322e194ff79741c7baa497c240f677f54b201b0efab44ca8e50f122b39123482"),
                Recipe(
                    fullAttentionLayerCount: 16,
                    keyValueHeadCount: 4,
                    temperature: 1.0),
                IsDefault: false,
                IsExplicitAlternative: false,
                SupportsVision: false,
                RecommendationPriority: 400,
                ReasoningProfile: LocalModelReasoningProfile.Qwen38),
            // unsloth publishes UD-Q4_K_M as two splits with the MTP head embedded in the
            // first. The second is the n-gram embedding table. Draft length, batching, the
            // F16 projector and the full trained context follow NVIDIA's Windows recipe for
            // the RTX PRO 6000. Its one tier's memory requirement is the only gate, so it is
            // the default on any GPU that holds the full context.
            new LocalModelInfo(
                Qwen4_35B_UnslothModelId,
                "Qwen4 35B-A3B (UD-Q4_K_M)",
                "Qwen4",
                "UD-Q4_K_M",
                ModelArtifact(
                    Qwen4_35B_UnslothModelId,
                    s_qwen4_35BUnslothSource,
                    "UD-Q4_K_M/Qwen4-35B-A3B-UD-Q4_K_M-00001-of-00002.gguf",
                    23_664_328_800,
                    "d37d19099ff3c2eebc58c0bea9e0919fb4a1a4697d61e6081660762489b5f433"),
                Recipe(
                    fullAttentionLayerCount: 10,
                    keyValueHeadCount: 2,
                    temperature: 1.0,
                    microBatchTokens: 2_048,
                    speculativeDraftMaxTokens: 3,
                    perLayerEmbeddingBytes: 11_520_258_048,
                    visionProjector: ModelArtifact(
                        "qwen4-35b-a3b-ud-mmproj-f16",
                        s_qwen4_35BUnslothSource,
                        "mmproj-F16.gguf",
                        899_283_200,
                        "3805de49141d2695d7d399ec67766b9f9d9b5f7b00050c1f3e78b3793be77ac6"),
                    backendSampling: true),
                IsDefault: false,
                IsExplicitAlternative: false,
                SupportsVision: true,
                RecommendationPriority: 600,
                // Holds the 36.1 GB download in the cache.
                MinimumFreeDiskBytes: 34L * 1024 * 1024 * 1024,
                ReasoningProfile: LocalModelReasoningProfile.Qwen4)
            {
                WeightShards =
                [
                    ModelArtifact(
                        "qwen4-35b-a3b-ud-q4-k-m-split-2",
                        s_qwen4_35BUnslothSource,
                        "UD-Q4_K_M/Qwen4-35B-A3B-UD-Q4_K_M-00002-of-00002.gguf",
                        11_520_258_240,
                        "419b93856e79a6f2338160d98d3b6b75042c57786af92c3010405b7b808dc4b4"),
                ],
            },
            // ggml-org publishes Qwen4 as three splits. The first holds only metadata,
            // the second includes the n-gram embedding table, which llama-server reads
            // from disk on demand.
            CreateQwen4_35B(),
            // unsloth publishes UD-IQ4_XS as two splits with the MTP head embedded in the
            // first. The second is the n-gram embedding table, which llama-server reads from
            // disk on demand. Batching, draft length, KV precision and sampling follow NVIDIA's
            // Windows recipe for 24 GB GeForce RTX GPUs.
            new LocalModelInfo(
                Qwen4_35B_Iq4XsModelId,
                "Qwen4 35B-A3B (UD-IQ4_XS)",
                "Qwen4",
                "UD-IQ4_XS",
                ModelArtifact(
                    Qwen4_35B_Iq4XsModelId,
                    s_qwen4_35BUnslothSource,
                    "UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf",
                    20_516_282_464,
                    "9ac1d6d207656af457571f7acd06896f0af1a71c40cd14ea1c99d2c1d2bd1832"),
                Recipe(
                    fullAttentionLayerCount: 10,
                    keyValueHeadCount: 2,
                    temperature: 1.0,
                    batchTokens: 1_024,
                    microBatchTokens: 512,
                    speculativeDraftMaxTokens: 3,
                    perLayerEmbeddingBytes: 11_520_258_048,
                    visionProjector: ModelArtifact(
                        "qwen4-35b-a3b-ud-mmproj-f16",
                        s_qwen4_35BUnslothSource,
                        "mmproj-F16.gguf",
                        899_283_200,
                        "3805de49141d2695d7d399ec67766b9f9d9b5f7b00050c1f3e78b3793be77ac6"),
                    backendSampling: true),
                IsDefault: false,
                IsExplicitAlternative: true,
                SupportsVision: true,
                RecommendationPriority: 0,
                // Holds the 32.9 GB download in the cache.
                MinimumFreeDiskBytes: 31L * 1024 * 1024 * 1024,
                ReasoningProfile: LocalModelReasoningProfile.Qwen4)
            {
                WeightShards =
                [
                    ModelArtifact(
                        "qwen4-35b-a3b-ud-iq4-xs-split-2",
                        s_qwen4_35BUnslothSource,
                        "UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf",
                        11_520_258_240,
                        "419b93856e79a6f2338160d98d3b6b75042c57786af92c3010405b7b808dc4b4"),
                ],
            },
            new LocalModelInfo(
                Qwen35BModelId,
                "Qwen3.6 35B-A3B (UD-Q4_K_M)",
                "Qwen3.6",
                "Q4_K_M",
                ModelArtifact(
                    Qwen35BModelId,
                    s_qwen35BSource,
                    "Qwen3.6-35B-A3B-UD-Q4_K_M.gguf",
                    22_663_387_424,
                    "0b21525e972670ed59e1812e170b27c26355381f0656ecc4e25617ece7dac58b"),
                Recipe(
                    fullAttentionLayerCount: 10,
                    keyValueHeadCount: 2,
                    temperature: 0.6,
                    speculativeDraftMaxTokens: 2),
                IsDefault: false,
                IsExplicitAlternative: true,
                SupportsVision: false,
                RecommendationPriority: 300,
                ReasoningProfile: LocalModelReasoningProfile.QwenOnOff),
            new LocalModelInfo(
                Qwen27BModelId,
                "Qwen3.6 27B (Q4_K_M)",
                "Qwen3.6",
                "Q4_K_M",
                ModelArtifact(
                    Qwen27BModelId,
                    s_qwen27BSource,
                    "Qwen3.6-27B-Q4_K_M.gguf",
                    17_106_773_120,
                    "a7cbd3ecc0e3f9b333edee61ae66bc87ed713c5d49587a8355814722ed329e0f"),
                Recipe(
                    fullAttentionLayerCount: 16,
                    keyValueHeadCount: 4,
                    temperature: 1.0),
                IsDefault: false,
                IsExplicitAlternative: true,
                SupportsVision: false,
                RecommendationPriority: 200,
                ReasoningProfile: LocalModelReasoningProfile.QwenOnOff),
            // RTX Spark SKU recipes below, offered by RtxSparkInferenceSelector
            // keyed off the detected Spark unified-memory SKU. RecommendationPriority: 0
            // alone does not exclude a model from the generic dGPU default pick --
            // it only loses every tie-break against a positive-priority model that
            // fits. LocalInferenceSelector.SelectDefaultModelAndProfile separately
            // excludes IsExplicitAlternative models at this priority (see its
            // comment) so the always-alternative-only ones can't still win by
            // tie-break/fallback ordering among themselves.
            new LocalModelInfo(
                Qwen35B_Q4KSModelId,
                "Qwen3.6 35B-A3B (UD-Q4_K_S)",
                "Qwen3.6",
                "UD-Q4_K_S",
                ModelArtifact(
                    Qwen35B_Q4KSModelId,
                    s_qwen35BSource,
                    "Qwen3.6-35B-A3B-UD-Q4_K_S.gguf",
                    21_388_319_008,
                    "2bee952b218e4a481430c59d8d3bdc7bae20bed0eb501326340c5fca7ae95d42"),
                Recipe(
                    fullAttentionLayerCount: 10,
                    keyValueHeadCount: 2,
                    temperature: 0.6,
                    speculativeDraftMaxTokens: 2),
                IsDefault: false,
                IsExplicitAlternative: false,
                SupportsVision: false,
                RecommendationPriority: 0,
                ReasoningProfile: LocalModelReasoningProfile.QwenOnOff),
            new LocalModelInfo(
                Qwen38_27B_DFlashModelId,
                "Qwen3.8 27B (UD-Q4_K_M, DFlash)",
                "Qwen3.8",
                "UD-Q4_K_M",
                ModelArtifact(
                    Qwen38_27B_DFlashModelId,
                    s_qwen38_27BSource,
                    "Qwen3.8-27B-UD-Q4_K_M.gguf",
                    16_464_440_224,
                    "322e194ff79741c7baa497c240f677f54b201b0efab44ca8e50f122b39123482"),
                Recipe(
                    fullAttentionLayerCount: 16,
                    keyValueHeadCount: 4,
                    temperature: 1.0,
                    batchTokens: 4_096,
                    microBatchTokens: 512,
                    speculativeDecoding: SpeculativeDecodingMode.DraftDFlash,
                    speculativeDraftMaxTokens: 7,
                    draftWeights: ModelArtifact(
                        "qwen3.8-27b-dflash2-q4-k-m",
                        s_qwen38_27BDFlashDraftSource,
                        "Qwen3.8-27B-DFlash2-Q4_K_M.gguf",
                        1_143_006_816,
                        "1a25c56858e1ebe93f2718ac1d49d1151f9323325c1bbfd6209370f4db131ebd")),
                IsDefault: false,
                IsExplicitAlternative: false,
                SupportsVision: false,
                RecommendationPriority: 0,
                ReasoningProfile: LocalModelReasoningProfile.Qwen38),
            new LocalModelInfo(
                Bonsai2ModelId,
                "Bonsai 2 27B (PTQ1_0, experimental)",
                "Qwen3.8",
                "PTQ1_0",
                new PinnedArtifact(
                    Bonsai2ModelId,
                    ArtifactRole.ModelWeights,
                    new HuggingFaceRevisionSource("prism-ml/Ternary-Bonsai-2-27B-gguf",
                        "b072e1d3b35a0a630cece372c2127528e0994386"),
                    "Ternary-Bonsai-2-27B-PTQ1_0.gguf",
                    5_946_648_928,
                    new Sha256Digest("53107f530aa52eb00912263ab1ee29bd199261c87cd7b4ad4ca1318c1fe33ee3"),
                    new CatalogProvenance("prism-bonsai-2", "Bonsai 2 27B", "Prism ML",
                        new Uri("https://huggingface.co/prism-ml/Ternary-Bonsai-2-27B-gguf"),
                        "Apache-2.0",
                        new Uri("https://huggingface.co/prism-ml/Ternary-Bonsai-2-27B-gguf/blob/b072e1d3b35a0a630cece372c2127528e0994386/LICENSE"),
                        "Pinned PTQ1_0 text-only profile with an 8K context and no speculative decoding.")),
                new LocalModelRunRecipe(512, 128, 1, 16, 4, 256, true, true,
                    SpeculativeDecodingMode.None, 0, new ModelSamplingPreset(1.0, 20, 0.95, 0.05, 1.0, 0.0)),
                IsDefault: false,
                IsExplicitAlternative: true,
                SupportsVision: false,
                RecommendationPriority: 100,
                RuntimeFamily: BonsaiRuntimeCatalog.Family,
                MinimumSystemMemoryBytes: 16L * 1024 * 1024 * 1024,
                MinimumFreeDiskBytes: 8L * 1024 * 1024 * 1024),
            CreateNemotronBolt(),
            CreateInkling2MiniIq3Xxs(),
            CreateInkling2MiniQ4KXl(),
        });

    // Retired from new installs and never offered, recommended, or selectable.
    // These entries exist only so an existing managed installation keeps
    // resolving its own pinned receipt and launching after upgrade. Pins are
    // reproduced exactly as they were installed; nothing is remapped.
    private static readonly ReadOnlyCollection<LocalModelInfo> s_legacyModels = Array.AsReadOnly(
        new[]
        {
            new LocalModelInfo(
                LegacyQwen4ModelId,
                "Qwen4 35B-A3B (UD-Q4_K_S)",
                "Qwen4",
                "UD-Q4_K_S",
                ModelArtifact(
                    LegacyQwen4ModelId,
                    s_legacyQwen4Source,
                    "UD-Q4_K_S/Qwen4-35B-A3B-UD-Q4_K_S-00001-of-00002.gguf",
                    22_655_508_576,
                    "2c7ff82385a3c49321cc38c45f9f69b637d896237ee9d8111c3dbe7b6c5e79df"),
                Recipe(
                    fullAttentionLayerCount: 10,
                    keyValueHeadCount: 2,
                    temperature: 1.0,
                    microBatchTokens: 1_024,
                    speculativeDraftMaxTokens: 2,
                    draftWeights: ModelArtifact(
                        "qwen4-35b-a3b-mtp-q8-0",
                        s_legacyQwen4Source,
                        "MTP/mtp-Qwen4-35B-A3B-Q8_0.gguf",
                        2_006_805_984,
                        "397b01d27efe1fc0f3f53bafb33f9d4f065cb1c22d7e4b5d042823e03b571f89"),
                    perLayerEmbeddingBytes: 11_520_258_048),
                IsDefault: false,
                IsExplicitAlternative: false,
                SupportsVision: false,
                RecommendationPriority: 0,
                MinimumFreeDiskBytes: 34L * 1024 * 1024 * 1024,
                ReasoningProfile: LocalModelReasoningProfile.Qwen4)
            {
                WeightShards =
                [
                    ModelArtifact(
                        "qwen4-35b-a3b-ud-q4-k-s-split-2",
                        s_legacyQwen4Source,
                        "UD-Q4_K_S/Qwen4-35B-A3B-UD-Q4_K_S-00002-of-00002.gguf",
                        11_520_258_240,
                        "419b93856e79a6f2338160d98d3b6b75042c57786af92c3010405b7b808dc4b4"),
                ],
            },
            new LocalModelInfo(
                Qwen9BModelId,
                "Qwen3.5 9B (Q4_K_M)",
                "Qwen3.5",
                "Q4_K_M",
                ModelArtifact(
                    Qwen9BModelId,
                    s_qwen9BSource,
                    "Qwen3.5-9B-Q4_K_M.gguf",
                    5_868_826_976,
                    "e8dd94817e95d6c0939102049d068418269978377b13616c4726235e232841fe"),
                Recipe(
                    fullAttentionLayerCount: 8,
                    keyValueHeadCount: 4,
                    temperature: 1.0),
                IsDefault: false,
                IsExplicitAlternative: false,
                SupportsVision: false,
                RecommendationPriority: 0,
                ReasoningProfile: LocalModelReasoningProfile.QwenOnOff),
            new LocalModelInfo(
                Qwen35B_IQ4XSModelId,
                "Qwen3.6 35B-A3B (UD-IQ4_XS)",
                "Qwen3.6",
                "UD-IQ4_XS",
                ModelArtifact(
                    Qwen35B_IQ4XSModelId,
                    s_qwen35BSource,
                    "Qwen3.6-35B-A3B-UD-IQ4_XS.gguf",
                    18_209_036_576,
                    "df27a780435b7b45c2597536112ea3cb091f8544c3d0c3318d9f4258b31f7adf"),
                Recipe(
                    fullAttentionLayerCount: 10,
                    keyValueHeadCount: 2,
                    temperature: 0.6,
                    speculativeDraftMaxTokens: 2),
                IsDefault: false,
                IsExplicitAlternative: false,
                SupportsVision: false,
                RecommendationPriority: 0,
                ReasoningProfile: LocalModelReasoningProfile.QwenOnOff),
        });

    private static readonly IReadOnlyDictionary<string, ReadOnlyCollection<LocalInferenceRunProfile>>
        s_profilesByModel = s_models
            .Select(model => (model, profiles: Array.AsReadOnly(
                model.Id == Bonsai2ModelId
                    ? [new LocalInferenceRunProfile("ctx-8192-f16", 8192,
                        KvCachePrecision.F16, KvCachePrecision.F16, KvCachePrecision.F16, KvCachePrecision.F16,
                        1536L * 1024 * 1024)]
                    : string.Equals(model.Id, Qwen35B_Q4KSModelId, StringComparison.Ordinal)
                    ? CreateRtxSpark48GbProfiles(model)
                    : string.Equals(model.Id, NemotronBoltModelId, StringComparison.Ordinal)
                        ? CreateNemotronBoltProfiles()
                        : string.Equals(model.Id, Qwen4_35BModelId, StringComparison.Ordinal)
                            ? CreateQwen4Profiles(model)
                        : string.Equals(model.Id, Qwen4_35B_Iq4XsModelId, StringComparison.Ordinal)
                            ? CreateQwen4Iq4XsProfiles(model)
                        : string.Equals(model.Id, Qwen4_35B_UnslothModelId, StringComparison.Ordinal)
                            ? CreateQwen4UnslothProfiles(model)
                        : IsInkling2Mini(model.Id)
                            ? CreateInkling2MiniProfiles()
                            : CreateProfiles(model))))
            .Concat(s_legacyModels
                .Select(model => (model, profiles: Array.AsReadOnly(
                    model.Id switch
                    {
                        // The retired 48GB SKU only shipped at its fixed tier.
                        Qwen35B_IQ4XSModelId => CreateRtxSpark48GbProfiles(model),
                        LegacyQwen4ModelId => CreateLegacyQwen4Profiles(model),
                        _ => CreateLegacyProfiles(model),
                    }))))
            .ToDictionary(
                entry => entry.model.Id,
                entry => entry.profiles,
                StringComparer.OrdinalIgnoreCase);

    // Profiles only RtxSparkInferenceSelector picks. They stay out of GetProfiles, so the
    // generic fit-test never offers them on a discrete GPU.
    private static readonly IReadOnlyDictionary<string, ReadOnlyCollection<LocalInferenceRunProfile>>
        s_rtxSparkProfilesByModel = new Dictionary<string, ReadOnlyCollection<LocalInferenceRunProfile>>(
            StringComparer.OrdinalIgnoreCase)
        {
            [Qwen4_35BModelId] = Array.AsReadOnly(CreateQwen4RtxSparkProfiles(Find(Qwen4_35BModelId)!)),
        };

    private static readonly ReadOnlyCollection<LocalModelInfo> s_explicitAlternatives =
        Array.AsReadOnly(s_models.Where(model => model.IsExplicitAlternative).ToArray());

    public static IReadOnlyList<LocalModelInfo> Models => s_models;

    public static LocalModelInfo Default => s_models.Single(model => model.IsDefault);

    public static IReadOnlyList<LocalModelInfo> ExplicitAlternatives => s_explicitAlternatives;

    /// <summary>Returns the supported profiles for a catalog or receipt-backed custom model.</summary>
    public static IReadOnlyList<LocalInferenceRunProfile> GetProfiles(LocalModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.CustomRecipe is { } custom)
            return LocalCustomModel.GetProfiles(custom);
        return s_profilesByModel.TryGetValue(model.Id, out ReadOnlyCollection<LocalInferenceRunProfile>? profiles)
            ? profiles
            : throw new ArgumentException("The model is not part of the local inference catalog.", nameof(model));
    }

    /// <summary>
    /// True when an installed receipt must be re-evaluated against its recorded plan
    /// rather than re-selected from the catalog (Bolt's fixed tiers, custom models).
    /// </summary>
    public static bool RequiresRecordedProfile(string? id) =>
        string.Equals(id, NemotronBoltModelId, StringComparison.OrdinalIgnoreCase) ||
        LocalCustomModel.IsCustomId(id);

    /// <summary>
    /// The model's profiles that apply only to RTX Spark, largest context first. Empty for
    /// models without one.
    /// </summary>
    public static IReadOnlyList<LocalInferenceRunProfile> GetRtxSparkProfiles(LocalModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.CustomRecipe is null &&
            s_rtxSparkProfilesByModel.TryGetValue(model.Id, out ReadOnlyCollection<LocalInferenceRunProfile>? profiles)
            ? profiles
            : [];
    }

    // Receipts name any profile an install could have recorded, RTX Spark's included.
    private static IEnumerable<LocalInferenceRunProfile> GetReceiptProfiles(LocalModelInfo model) =>
        GetProfiles(model).Concat(GetRtxSparkProfiles(model));

    /// <summary>Finds a profile by its stable receipt identifier.</summary>
    public static LocalInferenceRunProfile? FindProfile(LocalModelInfo model, string? profileId) =>
        string.IsNullOrWhiteSpace(profileId)
            ? null
            : GetReceiptProfiles(model).SingleOrDefault(profile =>
                string.Equals(profile.Id, profileId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds a profile by its persisted capacity and cache-precision settings.</summary>
    public static LocalInferenceRunProfile? FindProfile(
        LocalModelInfo model,
        int contextTokens,
        KvCachePrecision keyCachePrecision,
        KvCachePrecision valueCachePrecision,
        KvCachePrecision draftKeyCachePrecision,
        KvCachePrecision draftValueCachePrecision) =>
        GetReceiptProfiles(model).SingleOrDefault(profile =>
            profile.ContextTokens == contextTokens &&
            profile.KeyCachePrecision == keyCachePrecision &&
            profile.ValueCachePrecision == valueCachePrecision &&
            profile.DraftKeyCachePrecision == draftKeyCachePrecision &&
            profile.DraftValueCachePrecision == draftValueCachePrecision);

    /// <summary>Converts a cache precision to the llama-server command-line value.</summary>
    public static string ToLlamaServerCacheType(KvCachePrecision precision) => precision switch
    {
        KvCachePrecision.F16 => "f16",
        KvCachePrecision.Q8_0 => "q8_0",
        _ => throw new ArgumentOutOfRangeException(nameof(precision)),
    };

    /// <summary>Converts a cache precision to its user-facing display value.</summary>
    public static string ToDisplayCacheType(KvCachePrecision precision) => precision switch
    {
        KvCachePrecision.F16 => "F16",
        KvCachePrecision.Q8_0 => "Q8_0",
        _ => throw new ArgumentOutOfRangeException(nameof(precision)),
    };

    /// <summary>Finds a model currently offered for fresh Local AI selection.</summary>
    public static LocalModelInfo? Find(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : s_models.SingleOrDefault(model => string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves a model that an existing installation receipt may reference,
    /// including retired entries that are no longer offered for new installs.
    /// Use this only on installed-receipt validation, launch, and display
    /// paths. Fresh selection, recommendation, and eligibility must keep using
    /// <see cref="Find"/> and <see cref="Models"/> so retired models are never
    /// offered again; receipt-aware eligibility may resolve the installed model.
    /// </summary>
    public static LocalModelInfo? FindInstalled(string? id) =>
        Find(id) ??
        (string.IsNullOrWhiteSpace(id)
            ? null
            : s_legacyModels.SingleOrDefault(model =>
                string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Retains known earlier artifact pins under the same catalog id when the
    /// receipt names their source URL. Full receipt validation is still required.
    /// </summary>
    public static LocalModelInfo? FindInstalled(string? id, string? modelSourceUrl) =>
        string.Equals(id, NemotronBoltModelId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(modelSourceUrl, s_prereleaseNemotronBolt.Weights.DownloadUri.AbsoluteUri, StringComparison.Ordinal)
            ? s_prereleaseNemotronBolt
            : FindInstalled(id);

    /// <summary>
    /// As <see cref="FindInstalled(string?, string?)"/>, and also retains an earlier pin that
    /// differs only in an additional asset, which the receipt names in
    /// <paramref name="additionalAssetFileNames"/>. Full receipt validation is still required.
    /// </summary>
    public static LocalModelInfo? FindInstalled(
        string? id,
        string? modelSourceUrl,
        IEnumerable<string> additionalAssetFileNames)
    {
        ArgumentNullException.ThrowIfNull(additionalAssetFileNames);
        return string.Equals(id, Qwen4_35BModelId, StringComparison.OrdinalIgnoreCase) &&
            additionalAssetFileNames.Contains(Qwen4_35BEarlierDraftFileName, StringComparer.Ordinal)
                ? s_earlierDraftQwen4_35B
                : FindInstalled(id, modelSourceUrl);
    }

    /// <summary>True when the id resolves only to a retired catalog entry.</summary>
    public static bool IsLegacy(string? id) => Find(id) is null && FindInstalled(id) is not null;

    /// <summary>
    /// Everything setup downloads and llama-server loads for this recipe: the pinned
    /// weights plus the DFlash draft checkpoint and vision projector, if any. Use this for ranking, capacity
    /// checks, and user-facing download-size disclosure -- the draft checkpoint is a
    /// separate pinned artifact, not part of the target model's own weights, but it is
    /// still bytes the user consents to, setup fetches, and the runtime loads.
    /// </summary>
    public static long TotalDownloadSizeBytes(LocalModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.Weights.SizeBytes + AdditionalArtifacts(model).Sum(artifact => artifact.SizeBytes);
    }

    /// <summary>
    /// The bytes llama-server keeps resident for this recipe: every downloaded byte except
    /// the per-layer embedding table it reads from disk on demand. Use this for GPU capacity.
    /// </summary>
    public static long GpuResidentSizeBytes(LocalModelInfo model) =>
        TotalDownloadSizeBytes(model) - model.Recipe.PerLayerEmbeddingBytes;

    /// <summary>
    /// The recipe's additional pinned artifacts beyond its primary weights, in the
    /// fixed order every acquirer, manifest, and launch path must agree on. Today that
    /// is the draft checkpoint (DFlash drafter or separate MTP head), the weight shards, then
    /// the vision projector, each when the model pins one. The draft stays first and the
    /// projector last because launch paths find them by those positions.
    /// </summary>
    public static ImmutableArray<PinnedArtifact> AdditionalArtifacts(LocalModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return [.. new[] { model.Recipe.DraftWeights }.OfType<PinnedArtifact>(),
            .. model.WeightShards,
            .. new[] { model.Recipe.VisionProjector }.OfType<PinnedArtifact>()];
    }

    private static LocalInferenceRunProfile[] CreateProfiles(LocalModelInfo model) =>
    [
        Profile(model, NativeContextTokens, KvCachePrecision.F16),
        Profile(model, NativeContextTokens, KvCachePrecision.Q8_0),
        Profile(model, IntermediateContextTokens, KvCachePrecision.F16),
        Profile(model, IntermediateContextTokens, KvCachePrecision.Q8_0),
        Profile(model, ReducedContextTokens, KvCachePrecision.F16),
        Profile(model, ReducedContextTokens, KvCachePrecision.Q8_0),
        Profile(model, MinimumContextTokens, KvCachePrecision.F16),
        Profile(model, MinimumContextTokens, KvCachePrecision.Q8_0),
    ];

    // A retired model can only ever have been installed under the single
    // pre-profile recipe: native context with F16 KV. Exposing exactly that
    // profile keeps the existing receipt launchable while any other
    // combination still fails receipt validation instead of being remapped.
    private static LocalInferenceRunProfile[] CreateLegacyProfiles(LocalModelInfo model) =>
    [
        Profile(model, NativeContextTokens, KvCachePrecision.F16),
    ];

    // The RTX Spark 48GB-SKU recipe launches at a single fixed context/KV
    // tier (98,304 tokens, F16 KV) rather than the shared cross-product of
    // tiers other models expose.
    private static LocalInferenceRunProfile[] CreateRtxSpark48GbProfiles(LocalModelInfo model) =>
    [
        Profile(model, RtxSpark48GbContextTokens, KvCachePrecision.F16),
    ];

    // The two-split recipe used a 1,024-token micro-batch and no vision projector.
    private static LocalInferenceRunProfile[] CreateLegacyQwen4Profiles(LocalModelInfo model) =>
    [
        Profile(model, NativeContextTokens, KvCachePrecision.F16, 11L * 512 * 1024 * 1024),
        Profile(model, ReducedContextTokens, KvCachePrecision.F16, 3L * 1024 * 1024 * 1024),
        Profile(model, ReducedContextTokens, KvCachePrecision.Q8_0, 3L * 1024 * 1024 * 1024),
        Profile(model, MinimumContextTokens, KvCachePrecision.F16, 2L * 1024 * 1024 * 1024),
        Profile(model, MinimumContextTokens, KvCachePrecision.Q8_0, 2L * 1024 * 1024 * 1024),
    ];

    // Qwen4's workspace reserves are measured on an RTX PRO 6000 with llama-server b13171,
    // the Q4_0 MTP head, the 2,048-token micro-batch and the vision projector loaded: each
    // context filled to within 8,192 tokens, then an image request. Each reserve keeps at
    // least half a GiB above that peak. A 32 GB card runs 196,608 tokens, NVIDIA's RTX 5090
    // recipe. The 262,144 reserve is larger than its measurement needs, on purpose: tiers
    // are picked by total memory, and 262,144 would fit a 32 GB card's total but not the
    // memory Windows leaves free on it. The 196K and 262K Q8_0 tiers are left out.
    private static LocalInferenceRunProfile[] CreateQwen4Profiles(LocalModelInfo model) =>
    [
        Profile(model, NativeContextTokens, KvCachePrecision.F16, 13L * 512 * 1024 * 1024),
        Profile(model, IntermediateContextTokens, KvCachePrecision.F16, 4L * 1024 * 1024 * 1024),
        Profile(model, ReducedContextTokens, KvCachePrecision.F16, 13L * 256 * 1024 * 1024),
        Profile(model, ReducedContextTokens, KvCachePrecision.Q8_0, 13L * 256 * 1024 * 1024),
        Profile(model, MinimumContextTokens, KvCachePrecision.F16, 11L * 256 * 1024 * 1024),
        Profile(model, MinimumContextTokens, KvCachePrecision.Q8_0, 11L * 256 * 1024 * 1024),
    ];

    // NVIDIA's RTX Spark recipe for Qwen4 Q4_K_M: 763,904 tokens with F16 KV and a
    // 1,024-token batch and micro-batch. The recipe states a minimum of 47.27 GiB of GPU
    // memory, and this reserve makes the profile require that much, so a 48 GB Spark
    // (about 45.25 GiB visible) keeps the 262,144 tier and 64 GB and larger ones get this.
    private static LocalInferenceRunProfile[] CreateQwen4RtxSparkProfiles(LocalModelInfo model) =>
    [
        Profile(model, Qwen4RtxSparkContextTokens, KvCachePrecision.F16, 39L * 256 * 1024 * 1024) with
        {
            BatchTokens = 1_024,
            MicroBatchTokens = 1_024,
        },
    ];

    // The 96 GB recipe's one tier: the full trained context with F16 KV. The recipe is
    // offered only on cards that hold it, so it needs no smaller tier. The reserve is
    // measured on an RTX PRO 6000 with llama-server b13171, the same way as
    // CreateQwen4Profiles.
    private static LocalInferenceRunProfile[] CreateQwen4UnslothProfiles(LocalModelInfo model) =>
    [
        Profile(model, Qwen4TrainedContextTokens, KvCachePrecision.F16, 29L * 512 * 1024 * 1024),
    ];

    // The recipe's one tier: 93,184 tokens with Q8_0 KV. Measured on an RTX 3090 with
    // llama-server b13171 and the vision projector loaded, the same way as
    // CreateQwen4Profiles, it peaked at 22,800 MiB. An idle 24 GB card reports about
    // 23,336 MiB free, which leaves no room for the half-GiB guard the other Qwen4 tiers
    // keep: this reserve keeps 479 MiB, and the driver spills into system memory when
    // other apps use the card.
    private static LocalInferenceRunProfile[] CreateQwen4Iq4XsProfiles(LocalModelInfo model) =>
    [
        Profile(model, Qwen4Iq4XsContextTokens, KvCachePrecision.Q8_0, 7L * 256 * 1024 * 1024),
    ];

    private static LocalInferenceRunProfile Profile(
        LocalModelInfo model,
        int contextTokens,
        KvCachePrecision precision,
        long? workspaceReserveBytes = null)
    {
        long workspaceBytes = workspaceReserveBytes ?? contextTokens switch
        {
            NativeContextTokens => RuntimeWorkspaceReserveBytes,
            IntermediateContextTokens => IntermediateContextWorkspaceReserveBytes,
            ReducedContextTokens => ReducedContextWorkspaceReserveBytes,
            RtxSpark48GbContextTokens => ReducedContextWorkspaceReserveBytes,
            MinimumContextTokens => MinimumContextWorkspaceReserveBytes,
            _ => throw new ArgumentOutOfRangeException(nameof(contextTokens)),
        };
        return new LocalInferenceRunProfile(
            $"ctx-{contextTokens}-{ToLlamaServerCacheType(precision)}",
            contextTokens,
            precision,
            precision,
            precision,
            precision,
            workspaceBytes);
    }

    private static LocalModelInfo CreateQwen4_35B(bool earlierDraft = false) => new(
        Qwen4_35BModelId,
        "Qwen4 35B-A3B (Q4_K_M)",
        "Qwen4",
        "Q4_K_M",
        ModelArtifact(
            Qwen4_35BModelId,
            s_qwen4_35BSource,
            "Qwen4-35B-A3B-Q4_K_M-00001-of-00003.gguf",
            10_948_032,
            "3541f3a49fa532033534566924d059f408365636fb0bb7e43743e3a1868e972c"),
        Recipe(
            fullAttentionLayerCount: 10,
            keyValueHeadCount: 2,
            temperature: 1.0,
            microBatchTokens: 2_048,
            speculativeDraftMaxTokens: 2,
            draftWeights: earlierDraft
                ? ModelArtifact(
                    "qwen4-35b-a3b-mtp-q8-0",
                    s_qwen4_35BSource,
                    Qwen4_35BEarlierDraftFileName,
                    2_006_806_176,
                    "26cf4dec3de9cbca3ed3f5a72278b091f86ab90320d4eaffc2b1557b744f7eb2")
                : ModelArtifact(
                    "qwen4-35b-a3b-mtp-q4-0",
                    s_qwen4_35BSource,
                    "mtp-Qwen4-35B-A3B-Q4_0.gguf",
                    1_087_188_640,
                    "a0ffbc982c16e9a51d47a1cd71259ee1aef68bcf37f1435b1d6df23949e2ae57"),
            perLayerEmbeddingBytes: 11_520_258_048,
            visionProjector: ModelArtifact(
                "qwen4-35b-a3b-mmproj-q8-0",
                s_qwen4_35BSource,
                "mmproj-Qwen4-35B-A3B-Q8_0.gguf",
                614_194_208,
                "a9a7a9f782a7865bf7df063814d0c7914d4c726979c397f9bcad7bd8a79cc491"),
            backendSampling: true),
        IsDefault: true,
        IsExplicitAlternative: false,
        SupportsVision: true,
        RecommendationPriority: 500,
        // Holds the 34.6 GB download in the cache. The compatibility copy of
        // the metadata-only first split is 11 MB.
        MinimumFreeDiskBytes: 34L * 1024 * 1024 * 1024,
        ReasoningProfile: LocalModelReasoningProfile.Qwen4)
    {
        WeightShards =
        [
            ModelArtifact(
                "qwen4-35b-a3b-q4-k-m-split-2",
                s_qwen4_35BSource,
                "Qwen4-35B-A3B-Q4_K_M-00002-of-00003.gguf",
                27_989_660_224,
                "5adee87dac6970b651dae0221d822f8ffbe99f3dbd49b9f654c750ae091a0634"),
            ModelArtifact(
                "qwen4-35b-a3b-q4-k-m-split-3",
                s_qwen4_35BSource,
                "Qwen4-35B-A3B-Q4_K_M-00003-of-00003.gguf",
                4_897_230_240,
                "70d8ede707bb6c36bdd91c3d728b76378e61a991177cdcc7b65bee70dde5f5e7"),
        ],
        };

    private static PinnedArtifact ModelArtifact(
        string id,
        HuggingFaceRevisionSource source,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            ArtifactRole.ModelWeights,
            source,
            fileName,
            sizeBytes,
            new Sha256Digest(sha256),
            LocalInferenceCatalogProvenance.NvidiaCair);

    private static LocalModelRunRecipe Recipe(
        int fullAttentionLayerCount,
        int keyValueHeadCount,
        double temperature,
        int batchTokens = 4_096,
        int microBatchTokens = 4_096,
        SpeculativeDecodingMode speculativeDecoding = SpeculativeDecodingMode.DraftMtp,
        int speculativeDraftMaxTokens = 3,
        PinnedArtifact? draftWeights = null,
        long perLayerEmbeddingBytes = 0,
        PinnedArtifact? visionProjector = null,
        bool backendSampling = false) =>
        new(
            batchTokens: batchTokens,
            microBatchTokens: microBatchTokens,
            parallelRequests: 1,
            fullAttentionLayerCount: fullAttentionLayerCount,
            keyValueHeadCount: keyValueHeadCount,
            keyValueHeadDimension: 256,
            flashAttention: true,
            offloadAllLayers: true,
            speculativeDecoding: speculativeDecoding,
            speculativeDraftMaxTokens: speculativeDraftMaxTokens,
            sampling: new ModelSamplingPreset(
                Temperature: temperature,
                TopK: 20,
                TopP: 0.95,
                MinP: 0.0,
                RepetitionPenalty: 1.0,
                PresencePenalty: 0.0),
            draftWeights: draftWeights,
            visionProjector: visionProjector,
            perLayerEmbeddingBytes: perLayerEmbeddingBytes,
            backendSampling: backendSampling);
}
