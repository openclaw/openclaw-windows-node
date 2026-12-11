// <summary>
// Pins Thinking Machines' Inkling 2 Mini for Local AI, following NVIDIA's RTX Spark llama.cpp
// recipes (NVIDIA/local-ai-inference-recipes v0.75, models/thinkingmachines/inkling-2-mini): the
// UD-IQ3_XXS quantization for a 16 GB memory budget and UD-Q4_K_XL for a 24 GB one, both with
// a vision projector. Tier routing lives in RtxSparkInferenceSelector (32 GB RTX Spark default),
// RecommendationPriority (16 GB discrete default) and LocalInferenceOfferPolicy (picker options).
// Usage:
//   LocalModelInfo? model = LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniIq3XxsModelId);
//   var profiles = LocalModelCatalog.GetProfiles(model!);
// </summary>

namespace OpenClaw.Shared.Inference.Catalog;

public static partial class LocalModelCatalog
{
    /// <summary>NVIDIA's 16 GB-budget recipe: the default on 16 GB discrete GPUs and the 32 GB RTX Spark SKU.</summary>
    public const string Inkling2MiniIq3XxsModelId = "inkling-2-mini-ud-iq3-xxs";
    /// <summary>NVIDIA's 24 GB-budget recipe: an explicit option wherever it fits, never a default.</summary>
    public const string Inkling2MiniQ4KXlModelId = "inkling-2-mini-ud-q4-k-xl";

    /// <summary>
    /// Sits between Bonsai (100) and Qwen3.6 27B (200), so a card that cannot hold the
    /// higher-priority Qwen recipes picks Inkling 2 Mini while larger cards keep their default.
    /// </summary>
    internal const int Inkling2MiniIq3XxsRecommendationPriority = 150;

    /// <summary>The recipe's profile: 131,072 tokens with Q8_0 KV.</summary>
    internal const string Inkling2MiniRecipeProfileId = "ctx-131072-q8_0";

    // KV geometry for the capacity formula, from the GGUF metadata (architecture
    // inkling2_loop): 24 blocks, 8 KV heads of dimension 128. Twenty layers use a
    // 1,024-token sliding window, whose KV does not grow with context and is covered by
    // the workspace reserve. Layers 5, 11, 17 and 23 attend to the full context, and
    // layers 6..17 run three times (loop.start 6, loop.end 18, loop.count 3), so the
    // looped full-attention layers 11 and 17 are counted once per pass: 2 + 2 * 3 = 8.
    // Workspace measured on an RTX Spark N1X (driver 621.47) as GPU memory in use above idle
    // (302 MiB), after loading and after a text, tool, image and 9K-token prompt run at
    // 131,072 tokens with Q8_0 KV. UD-IQ3_XXS, re-measured on the official b13075 ARM64
    // runtime with the v0.75 flags (-b 512 -ub 256, one context checkpoint, 256 image
    // tokens): 14,552 MiB after loading and 14,692 MiB (15,405,678,592 bytes) after the
    // probes. Less the pinned weights and projector (12,009,221,728 bytes) and the
    // 2,281,701,376 bytes this formula charges for KV, that leaves 1.11 GB for compute
    // buffers, sliding-window and loop state, and the CUDA context. UD-Q4_K_XL was measured
    // only on the earlier b12957 runtime and pre-v0.75 flags: 21.36 GB, 0.81 GB of overhead.
    // The Spark drives no display from that memory; an x64 discrete GPU usually also drives
    // the display and runs with fit = off, so the 131,072-token profile reserves 3 GiB,
    // keeping about 2.1 GB of guard over the b13075 measurement. A 16 GiB card
    // therefore gets the 65,536-token profile, while the 32 GB Spark and 24 GiB cards keep
    // 131,072. The 65,536-token profile keeps 2 GiB: measured on b13075 at 65,536 tokens it
    // used 13,380 MiB above idle, leaving about 1.27 GB of guard on a 16 GiB card, and it
    // does not depend on the layer-count estimate above being exact.
    private const int Inkling2FullAttentionKvLayerCount = 8;
    private const int Inkling2KeyValueHeadCount = 8;
    private const int Inkling2KeyValueHeadDimension = 128;
    private const long Inkling2RecipeContextWorkspaceBytes = 3L * 1024 * 1024 * 1024;
    private const long Inkling2MinimumContextWorkspaceBytes = 2L * 1024 * 1024 * 1024;

    // Properties, not static fields: the catalog's model list in LocalModelCatalog.cs is
    // itself a static field, and field initializers in another partial file may not have
    // run when it builds these models.
    private static HuggingFaceRevisionSource Inkling2MiniSource => new(
        "unsloth/Inkling-2-Mini-GGUF",
        "8078d149286eec7193795413b9e0643da6d11fa1");

    // The 16 GB recipe pairs the weights with the smaller Q8_0 projector from ggml-org.
    private static HuggingFaceRevisionSource Inkling2MiniQ8ProjectorSource => new(
        "ggml-org/Inkling-2-Mini-GGUF",
        "0bdc580634ceac4c4d921f452777bf44228de9af");

    private static LocalModelInfo CreateInkling2MiniIq3Xxs() => CreateInkling2Mini(
        Inkling2MiniIq3XxsModelId,
        "UD-IQ3_XXS",
        ModelArtifact(
            Inkling2MiniIq3XxsModelId,
            Inkling2MiniSource,
            "Inkling-2-Mini-UD-IQ3_XXS.gguf",
            11_663_310_784,
            "fd9ccedae17c1bb89744612fbb46730b5275f2a342133d0419776bd1ae311657"),
        ModelArtifact(
            "inkling-2-mini-vision-projector-q8-0",
            Inkling2MiniQ8ProjectorSource,
            "mmproj-Inkling-2-Mini-Q8_0.gguf",
            345_910_944,
            "233287272ec5ac39b4168677aba54a4c024f202410f5629fac1830e1059f8abb"),
        batchTokens: 512,
        microBatchTokens: 256,
        // The 16 GB recipe caps each image at 256 tokens; the 24 GB recipe leaves the
        // projector's own limit.
        imageMaxTokens: 256,
        Inkling2MiniIq3XxsRecommendationPriority);

    private static LocalModelInfo CreateInkling2MiniQ4KXl() => CreateInkling2Mini(
        Inkling2MiniQ4KXlModelId,
        "UD-Q4_K_XL",
        ModelArtifact(
            Inkling2MiniQ4KXlModelId,
            Inkling2MiniSource,
            "Inkling-2-Mini-UD-Q4_K_XL.gguf",
            17_629_760_736,
            "e64276656f072e9b2197a61723667cbdb71da66a716ffd966e572c21088f3cd3"),
        ModelArtifact(
            "inkling-2-mini-vision-projector-bf16",
            Inkling2MiniSource,
            "mmproj-BF16.gguf",
            641_805_760,
            "2c165c78790e78a3f45a2d1e9e931083e52ee69d45ff2a0dc9c281fdf1a666e7"),
        batchTokens: 256,
        microBatchTokens: 256,
        imageMaxTokens: null,
        recommendationPriority: 0);

    private static LocalModelInfo CreateInkling2Mini(
        string id,
        string quantization,
        PinnedArtifact weights,
        PinnedArtifact visionProjector,
        int batchTokens,
        int microBatchTokens,
        int? imageMaxTokens,
        int recommendationPriority) => new(
        id,
        $"Inkling 2 Mini ({quantization})",
        "Inkling 2",
        quantization,
        weights,
        new LocalModelRunRecipe(
            batchTokens: batchTokens,
            microBatchTokens: microBatchTokens,
            parallelRequests: 1,
            fullAttentionLayerCount: Inkling2FullAttentionKvLayerCount,
            keyValueHeadCount: Inkling2KeyValueHeadCount,
            keyValueHeadDimension: Inkling2KeyValueHeadDimension,
            flashAttention: true,
            offloadAllLayers: true,
            speculativeDecoding: SpeculativeDecodingMode.None,
            speculativeDraftMaxTokens: 0,
            // The recipe's sampling, which is also the GGUF's own general.sampling.* default.
            sampling: new ModelSamplingPreset(
                Temperature: 1.0,
                TopK: 0,
                TopP: 1.0,
                MinP: 0.0,
                RepetitionPenalty: 1.0,
                PresencePenalty: 0.0),
            // Both recipes run with --cache-ram 0. The 16 GB recipe keeps one context
            // checkpoint (--ctx-checkpoints 1). The 24 GB recipe passes no checkpoint flag,
            // which would mean llama-server's default of 32 serialized checkpoints in system
            // memory; it gets the same single checkpoint so both quantizations stay bounded.
            promptCacheMiB: 0,
            maximumContextCheckpoints: 1,
            visionProjector: visionProjector,
            // Both recipes sample the target in the backend (--backend-sampling).
            backendSampling: true,
            imageMaxTokens: imageMaxTokens),
        IsDefault: false,
        IsExplicitAlternative: true,
        SupportsVision: true,
        RecommendationPriority: recommendationPriority,
        RuntimeFamily: LlamaRuntimeCatalog.Cuda135RuntimeFamily,
        // The embedded chat template (tokenizer.chat_template) maps reasoning_effort
        // through none, minimal, low, medium, high, xhigh and max and rejects anything
        // else. The Qwen3.8 vocabulary (none, low, medium, high) is a subset of that.
        ReasoningProfile: LocalModelReasoningProfile.Qwen38);

    /// <summary>True for either Inkling 2 Mini quantization.</summary>
    internal static bool IsInkling2Mini(string? id) =>
        string.Equals(id, Inkling2MiniIq3XxsModelId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id, Inkling2MiniQ4KXlModelId, StringComparison.OrdinalIgnoreCase);

    // The recipe's own tier first, then the fallback that fits a smaller memory budget.
    private static LocalInferenceRunProfile[] CreateInkling2MiniProfiles() =>
    [
        Inkling2MiniProfile(ReducedContextTokens, Inkling2RecipeContextWorkspaceBytes),
        Inkling2MiniProfile(MinimumContextTokens, Inkling2MinimumContextWorkspaceBytes),
    ];

    private static LocalInferenceRunProfile Inkling2MiniProfile(int contextTokens, long workspaceBytes) => new(
        $"ctx-{contextTokens}-{ToLlamaServerCacheType(KvCachePrecision.Q8_0)}",
        contextTokens,
        KvCachePrecision.Q8_0,
        KvCachePrecision.Q8_0,
        KvCachePrecision.Q8_0,
        KvCachePrecision.Q8_0,
        workspaceBytes);
}
