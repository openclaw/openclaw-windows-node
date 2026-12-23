// <summary>
// Builds the deterministic launch plan for the managed llama-server router: validates the
// qualified install receipt against the runtime/model catalogs, emits the fixed loopback
// argument list, environment (CUDA device pinning), and generates the lazy-load model preset
// consumed by the router at startup.
// Usage:
//   var plan = LlamaServerRouterConfiguration.Build(paths, install);
//   // plan.Arguments -> fixed loopback argv; plan.Environment -> CUDA device pinning;
//   // plan.PresetPath / plan.PresetContent -> write PresetContent to PresetPath before launch;
//   // plan.ModelAlias -> the model id the router exposes.
// </summary>
using OpenClaw.Shared.Inference.Catalog;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenClaw.Connection.LocalAi;

/// <summary>Represents the deterministic argv, environment, preset, and model alias for one router launch.</summary>
public sealed record LlamaServerRouterLaunchPlan(
    ImmutableArray<string> Arguments,
    ImmutableDictionary<string, string> Environment,
    string PresetPath,
    string PresetContent,
    string ModelAlias);

/// <summary>Builds deterministic llama-server launch plans from validated Local AI installation receipts.</summary>
public static class LlamaServerRouterConfiguration
{
    /// <summary>Resolves and validates the exact qualified runtime, model, and profile recorded by an install receipt.</summary>
    public static LocalInferencePlan ResolveInstalledPlan(LocalAiResolvedInstall install)
    {
        ArgumentNullException.ThrowIfNull(install);
        LocalAiInstallManifest manifest = install.Manifest;
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.FindInstalled(manifest.RuntimeId)
            ?? throw new InvalidDataException("The managed llama-server runtime is no longer qualified.");
        LocalModelInfo model = LocalAiInstalledModel.Resolve(manifest)
            ?? throw new InvalidDataException("The managed local AI model is no longer qualified.");
        return new LocalInferencePlan(runtime, model, ResolveQualifiedReceipt(manifest, runtime, model),
            LocalInferenceModelSelectionOrigin.Explicit, manifest.SelectedGpuId);
    }

    /// <summary>Builds the inspection launch plan using receipt paths for a validated Local AI install.</summary>
    public static LlamaServerRouterLaunchPlan Build(
        LocalAiPaths paths,
        LocalAiResolvedInstall install,
        int? listenPort = null) =>
        BuildCore(paths, install, install.ModelPath, verifiedDraftModelPath: null, listenPort, verifiedVisionProjectorPath: null);

    /// <param name="verifiedDraftModelPath">
    /// The draft checkpoint's handle-resolved physical path, from the same verification
    /// that opened it. Passing the persisted snapshot path instead would let a
    /// snapshot-link replacement change the file llama-server finally opens, which is
    /// exactly what resolving the primary model through its own handle prevents.
    /// <paramref name="verifiedVisionProjectorPath"/> follows the same rule for the projector.
    /// </param>
    internal static LlamaServerRouterLaunchPlan BuildForVerifiedRuntime(
        LocalAiPaths paths,
        LocalAiResolvedInstall install,
        string verifiedModelPath,
        string? verifiedDraftModelPath,
        int? listenPort = null,
        string? verifiedVisionProjectorPath = null) =>
        BuildCore(paths, install, verifiedModelPath, verifiedDraftModelPath, listenPort, verifiedVisionProjectorPath);

    private static LlamaServerRouterLaunchPlan BuildCore(
        LocalAiPaths paths,
        LocalAiResolvedInstall install,
        string modelPath,
        string? verifiedDraftModelPath,
        int? listenPort,
        string? verifiedVisionProjectorPath)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(install);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);

        LocalAiInstallManifest manifest = install.Manifest;
        int port = listenPort ?? manifest.RequestedPort;
        LocalAiPortPolicy.Validate(port);
        // FindInstalled, not Variants: an installation recorded before the last
        // runtime bump must keep launching until setup upgrades it, instead of being
        // stranded the moment the catalog moves to a newer pinned release.
        LocalInferencePlan installedPlan = ResolveInstalledPlan(install);
        LocalModelInfo model = installedPlan.Model;
        LocalInferenceRunProfile profile = installedPlan.Profile;
        string? draftModelPath = ResolveDraftModelPath(manifest, model, verifiedDraftModelPath);
        // The projector is the last additional asset, after the draft checkpoint and weight shards.
        string? visionProjectorPath = model.Recipe.VisionProjector is null
            ? null
            : verifiedVisionProjectorPath ?? manifest.AdditionalModelPathsOrEmpty[^1];

        string presetPath = paths.ResolveContainedPath(
            Path.GetRelativePath(paths.RootDirectory, paths.RouterPresetPath),
            nameof(paths.RouterPresetPath));
        var arguments = ImmutableArray.Create(
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--models-preset", presetPath,
            "--models-max", "1",
            "--models-autoload",
            "--no-webui",
            "--metrics",
            "--offline",
            "--cors-origins", "localhost",
            "--log-verbosity", "4",
            "--no-log-prefix",
            "--no-log-timestamps");

        return new LlamaServerRouterLaunchPlan(
            arguments,
            ImmutableDictionary<string, string>.Empty
                .WithComparers(StringComparer.OrdinalIgnoreCase)
                .Add("CUDA_VISIBLE_DEVICES", manifest.SelectedGpuId),
            presetPath,
            BuildPreset(model, profile, modelPath, draftModelPath, visionProjectorPath),
            model.Id);
    }

    private static LocalInferenceRunProfile ResolveQualifiedReceipt(
        LocalAiInstallManifest manifest,
        LlamaRuntimeVariant runtime,
        LocalModelInfo model)
    {
        ValidateArtifactReceipts(manifest, runtime, model);
        return LocalModelCatalog.FindProfile(
            model,
            manifest.ContextLength,
            manifest.KeyCachePrecision,
            manifest.ValueCachePrecision,
            manifest.DraftKeyCachePrecision,
            manifest.DraftValueCachePrecision)
            ?? throw new InvalidDataException(
                "The managed local AI context and KV cache receipt do not match a qualified catalog profile.");
    }

    internal static void ValidateArtifactReceipts(
        LocalAiInstallManifest manifest,
        LlamaRuntimeVariant runtime,
        LocalModelInfo model)
    {
        Architecture expectedArchitecture = manifest.Architecture switch
        {
            "x64" => Architecture.X64,
            "arm64" => Architecture.Arm64,
            _ => throw new InvalidDataException("The managed local AI architecture is invalid."),
        };
        if (runtime.Architecture != expectedArchitecture)
        {
            throw new InvalidDataException("The managed local AI architecture and runtime receipt do not match.");
        }
        if (!string.Equals(runtime.Family, model.RuntimeFamily, StringComparison.Ordinal))
            throw new InvalidDataException("The managed model requires a different llama-server runtime family.");
        if (!string.Equals(manifest.EngineVersion, runtime.ReleaseTag, StringComparison.Ordinal) ||
            !string.Equals(manifest.ModelAlias, model.Id, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The managed local AI model recipe receipt does not match the qualified catalog.");
        }

        if (manifest.RuntimeAssets.Length != runtime.Artifacts.Count ||
            runtime.Artifacts.Any(artifact => !manifest.RuntimeAssets.Any(receipt =>
                string.Equals(receipt.FileName, Path.GetFileName(artifact.RelativePath), StringComparison.Ordinal) &&
                string.Equals(receipt.SourceUrl, artifact.DownloadUri.AbsoluteUri, StringComparison.Ordinal) &&
                receipt.SizeBytes == artifact.SizeBytes &&
                string.Equals(receipt.Sha256, artifact.Sha256.Value, StringComparison.Ordinal))))
        {
            throw new InvalidDataException("The managed llama-server artifact receipts do not match the qualified catalog.");
        }

        if (model.Weights.Source is not HuggingFaceRevisionSource source ||
            !string.Equals(manifest.ModelId, $"{source.RepositoryId}@{source.RevisionSha}", StringComparison.Ordinal) ||
            !string.Equals(manifest.ModelAsset.FileName, Path.GetFileName(model.Weights.RelativePath), StringComparison.Ordinal) ||
            manifest.ModelAsset.SizeBytes != model.Weights.SizeBytes ||
            !string.Equals(manifest.ModelAsset.Sha256, model.Weights.Sha256.Value, StringComparison.Ordinal) ||
            !string.Equals(manifest.ModelAsset.SourceUrl, model.Weights.DownloadUri.AbsoluteUri, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The managed model artifact receipt does not match the qualified catalog.");
        }

        ImmutableArray<PinnedArtifact> expectedAdditionalArtifacts = LocalModelCatalog.AdditionalArtifacts(model);
        if (manifest.AdditionalModelAssetsOrEmpty.Length != expectedAdditionalArtifacts.Length ||
            manifest.AdditionalModelPathsOrEmpty.Length != expectedAdditionalArtifacts.Length)
        {
            throw new InvalidDataException(
                "The managed additional model asset receipts do not match the qualified catalog.");
        }
        for (int i = 0; i < expectedAdditionalArtifacts.Length; i++)
        {
            PinnedArtifact artifact = expectedAdditionalArtifacts[i];
            LocalAiAssetReceipt receipt = manifest.AdditionalModelAssetsOrEmpty[i];
            if (!string.Equals(receipt.FileName, Path.GetFileName(artifact.RelativePath), StringComparison.Ordinal) ||
                receipt.SizeBytes != artifact.SizeBytes ||
                !string.Equals(receipt.Sha256, artifact.Sha256.Value, StringComparison.Ordinal) ||
                !string.Equals(receipt.SourceUrl, artifact.DownloadUri.AbsoluteUri, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "The managed additional model asset receipts do not match the qualified catalog.");
            }
        }
    }

    /// <summary>
    /// Fails unless every split of the model's weights is a sibling of the first split under
    /// its pinned file name. llama-server derives the other split paths from the first one,
    /// so a split resolved elsewhere, such as a hub-cache blob, would not be found.
    /// <paramref name="additionalPaths"/> follows <see cref="LocalModelCatalog.AdditionalArtifacts"/>.
    /// </summary>
    internal static void ValidateSplitWeightsColocated(
        LocalModelInfo model,
        string modelPath,
        IReadOnlyList<string> additionalPaths)
    {
        if (model.WeightShards.IsEmpty)
            return;
        string? directory = Path.GetDirectoryName(modelPath);
        bool colocated = HasPinnedName(modelPath, model.Weights);
        int first = model.Recipe.DraftWeights is null ? 0 : 1;
        for (int index = 0; colocated && index < model.WeightShards.Length; index++)
        {
            colocated = first + index < additionalPaths.Count &&
                string.Equals(Path.GetDirectoryName(additionalPaths[first + index]), directory, StringComparison.OrdinalIgnoreCase) &&
                HasPinnedName(additionalPaths[first + index], model.WeightShards[index]);
        }
        if (!colocated)
            throw new SplitWeightsNotColocatedException();

        static bool HasPinnedName(string path, PinnedArtifact artifact) =>
            string.Equals(Path.GetFileName(path), artifact.RelativePath.Split('/')[^1], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The DFlash draft checkpoint's path for the preset. Prefers the handle-resolved
    /// physical path supplied by the caller that verified and still holds the file, so a
    /// snapshot-link replacement cannot change the identity llama-server opens. Falls
    /// back to the persisted receipt path only for callers that do not verify first
    /// (<see cref="Build"/>, used for inspection rather than launch). Null for recipes
    /// with no separate draft checkpoint. Callers must validate the manifest via
    /// <see cref="ValidateArtifactReceipts"/> first, which guarantees
    /// <c>AdditionalModelPaths</c> has one entry per catalog-pinned artifact.
    /// </summary>
    private static string? ResolveDraftModelPath(
        LocalAiInstallManifest manifest,
        LocalModelInfo model,
        string? verifiedDraftModelPath)
    {
        if (model.Recipe.DraftWeights is null)
            return null;
        return string.IsNullOrWhiteSpace(verifiedDraftModelPath)
            ? manifest.AdditionalModelPathsOrEmpty[0]
            : verifiedDraftModelPath;
    }

    internal static string BuildPreset(
        LocalModelInfo model,
        LocalInferenceRunProfile profile,
        string modelPath,
        string? draftModelPath,
        string? visionProjectorPath = null)
    {
        if (modelPath.IndexOfAny(['\r', '\n']) >= 0)
            throw new InvalidDataException("The managed model path cannot be represented safely in a llama-server preset.");
        if (draftModelPath is not null && draftModelPath.IndexOfAny(['\r', '\n']) >= 0)
            throw new InvalidDataException("The managed draft model path cannot be represented safely in a llama-server preset.");
        if (visionProjectorPath is not null && visionProjectorPath.IndexOfAny(['\r', '\n']) >= 0)
            throw new InvalidDataException("The managed vision projector path cannot be represented safely in a llama-server preset.");

        LocalModelRunRecipe recipe = model.Recipe;
        if (recipe.SpeculativeDecoding == SpeculativeDecodingMode.DraftDFlash && draftModelPath is null)
            throw new InvalidDataException("Draft-flash decoding requires a resolved draft model path.");
        ModelSamplingPreset sampling = recipe.Sampling;
        var preset = new StringBuilder();
        preset.AppendLine("version = 1");
        preset.AppendLine();
        preset.Append('[').Append(model.Id).AppendLine("]");
        preset.Append("model = ").AppendLine(modelPath);
        if (visionProjectorPath is not null)
            preset.Append("mmproj = ").AppendLine(visionProjectorPath);
        preset.AppendLine("load-on-startup = false");
        preset.Append("ctx-size = ").AppendLine(Invariant(profile.ContextTokens));
        preset.Append("n-predict = ").AppendLine(Invariant(LocalAiGatewayProviderDefinition.GetMaximumOutputTokens(profile.ContextTokens)));
        preset.Append("parallel = ").AppendLine(Invariant(recipe.ParallelRequests));
        preset.Append("cache-type-k = ").AppendLine(LocalModelCatalog.ToLlamaServerCacheType(profile.KeyCachePrecision));
        preset.Append("cache-type-v = ").AppendLine(LocalModelCatalog.ToLlamaServerCacheType(profile.ValueCachePrecision));
        preset.Append("cache-type-k-draft = ").AppendLine(LocalModelCatalog.ToLlamaServerCacheType(profile.DraftKeyCachePrecision));
        preset.Append("cache-type-v-draft = ").AppendLine(LocalModelCatalog.ToLlamaServerCacheType(profile.DraftValueCachePrecision));
        preset.Append("batch-size = ").AppendLine(Invariant(profile.BatchTokens ?? recipe.BatchTokens));
        preset.Append("ubatch-size = ").AppendLine(Invariant(profile.MicroBatchTokens ?? recipe.MicroBatchTokens));
        preset.AppendLine("flash-attn = on");
        preset.AppendLine("gpu-layers = all");
        preset.AppendLine("split-mode = none");
        preset.AppendLine("main-gpu = 0");
        preset.AppendLine("fit = off");
        preset.AppendLine("load-mode = dio");
        if (recipe.PerLayerEmbeddingBytes > 0)
        {
            // Direct I/O turns llama.cpp's automatic lazy mode off, so ask for it explicitly
            // and keep the table in mapped CPU memory, read row by row from disk.
            preset.AppendLine("lazy-mode = on");
            preset.AppendLine("override-tensor = per_layer_token_embd=CPU");
        }
        if (recipe.PromptCacheMiB is { } cacheMiB)
            preset.Append("cache-ram = ").AppendLine(Invariant(cacheMiB));
        if (recipe.MaximumContextCheckpoints is { } checkpoints)
            preset.Append("ctx-checkpoints = ").AppendLine(Invariant(checkpoints));
        // The lines below exist only for recipes that set them, so every other model's
        // preset is unchanged.
        if (recipe.ImageMaxTokens is { } imageMaxTokens)
            preset.Append("image-max-tokens = ").AppendLine(Invariant(imageMaxTokens));
        switch (recipe.SpeculativeDecoding)
        {
            case SpeculativeDecodingMode.DraftMtp:
                preset.AppendLine("spec-type = draft-mtp");
                if (draftModelPath is not null)
                    preset.Append("spec-draft-model = ").AppendLine(draftModelPath);
                preset.Append("spec-draft-n-max = ").AppendLine(Invariant(recipe.SpeculativeDraftMaxTokens));
                preset.AppendLine("spec-draft-backend-sampling = true");
                break;
            case SpeculativeDecodingMode.DraftDFlash:
                preset.AppendLine("spec-type = draft-dflash");
                preset.Append("spec-draft-model = ").AppendLine(draftModelPath);
                if (recipe.DraftGpuLayers is { } draftGpuLayers)
                    preset.Append("spec-draft-ngl = ").AppendLine(Invariant(draftGpuLayers));
                preset.Append("spec-draft-n-max = ").AppendLine(Invariant(recipe.SpeculativeDraftMaxTokens));
                preset.AppendLine("spec-draft-backend-sampling = true");
                break;
            case SpeculativeDecodingMode.None:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(recipe.SpeculativeDecoding));
        }
        preset.Append("temperature = ").AppendLine(Invariant(sampling.Temperature));
        preset.Append("top-k = ").AppendLine(Invariant(sampling.TopK));
        preset.Append("top-p = ").AppendLine(Invariant(sampling.TopP));
        preset.Append("min-p = ").AppendLine(Invariant(sampling.MinP));
        preset.Append("repeat-penalty = ").AppendLine(Invariant(sampling.RepetitionPenalty));
        preset.Append("presence-penalty = ").AppendLine(Invariant(sampling.PresencePenalty));
        if (recipe.BackendSampling)
            preset.AppendLine("backend-sampling = true");
        preset.AppendLine("jinja = true");
        // Keep llama-server at its default auto mode so each request can turn reasoning off.
        preset.AppendLine("reasoning-format = deepseek");
        preset.AppendLine("context-shift = true");
        return preset.ToString();
    }

    private static string Invariant<T>(T value) where T : IFormattable =>
        value.ToString(null, CultureInfo.InvariantCulture);
}

/// <summary>
/// Thrown when a model's split weight files cannot be loaded because they are not side by side
/// under their pinned names. The runtime publishes it as
/// <see cref="LocalAiRuntimeDetailCode.SplitWeightsNotColocated"/> so clients can localize it.
/// </summary>
public sealed class SplitWeightsNotColocatedException() : IOException(
    "The model's split weight files aren't stored together, so llama-server can't load them. " +
    "Delete the model's snapshot folder in the Hugging Face cache, then run Local AI setup again.");
