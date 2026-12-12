using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using System.Collections.Immutable;
using System.Text.Json;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.Connection.Tests;

/// <summary>
/// Inkling 2 Mini launch contract: the llama-server preset carries NVIDIA's recipe values,
/// an install receipt resolves to the exact catalog model, runtime and recorded profile,
/// and the Gateway provider advertises the reasoning vocabulary its chat template accepts.
/// </summary>
public sealed class LocalAiInkling2RuntimeTests
{
    private const string Iq3Xxs = LocalModelCatalog.Inkling2MiniIq3XxsModelId;
    private const string Q4KXl = LocalModelCatalog.Inkling2MiniQ4KXlModelId;

    /// <summary>Model, architecture, context, batch, micro-batch and projector file name.</summary>
    public static TheoryData<string, string, int, int, int, string> PresetCases => new()
    {
        { Iq3Xxs, "arm64", 131072, 512, 256, "mmproj-Inkling-2-Mini-Q8_0.gguf" },
        { Iq3Xxs, "x64", 65536, 512, 256, "mmproj-Inkling-2-Mini-Q8_0.gguf" },
        { Q4KXl, "x64", 131072, 256, 256, "mmproj-BF16.gguf" },
        { Q4KXl, "arm64", 65536, 256, 256, "mmproj-BF16.gguf" },
    };

    public static TheoryData<string, string, int> ReceiptCases
    {
        get
        {
            var cases = new TheoryData<string, string, int>();
            foreach (string model in new[] { Iq3Xxs, Q4KXl })
                foreach (string architecture in new[] { "x64", "arm64" })
                    foreach (int context in new[] { 131072, 65536 })
                        cases.Add(model, architecture, context);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(PresetCases))]
    public void Preset_UsesTheRecipeValuesAndTheReceiptProjector(
        string modelId, string architecture, int context, int batch, int microBatch, string projectorFile)
    {
        using var temp = new TempDirectory("inkling2-preset-");
        var paths = new LocalAiPaths(temp.Path);
        LocalAiResolvedInstall install = Resolve(paths, Manifest(temp, modelId, architecture, context));

        LlamaServerRouterLaunchPlan launch = LlamaServerRouterConfiguration.Build(paths, install);
        IReadOnlyDictionary<string, string> preset = ParseSection(launch.PresetContent, modelId);

        Assert.Equal(modelId, launch.ModelAlias);
        Assert.Equal(install.ModelPath, preset["model"]);
        // The projector is the receipt's last additional model path.
        string projectorPath = install.Manifest.AdditionalModelPathsOrEmpty[^1];
        Assert.Equal(projectorFile, Path.GetFileName(projectorPath));
        Assert.Equal(projectorPath, preset["mmproj"]);
        Assert.Equal(context.ToString(System.Globalization.CultureInfo.InvariantCulture), preset["ctx-size"]);
        Assert.Equal("8192", preset["n-predict"]);
        Assert.Equal("1", preset["parallel"]);
        Assert.Equal("q8_0", preset["cache-type-k"]);
        Assert.Equal("q8_0", preset["cache-type-v"]);
        Assert.Equal(batch.ToString(System.Globalization.CultureInfo.InvariantCulture), preset["batch-size"]);
        Assert.Equal(microBatch.ToString(System.Globalization.CultureInfo.InvariantCulture), preset["ubatch-size"]);
        Assert.Equal("on", preset["flash-attn"]);
        Assert.Equal("all", preset["gpu-layers"]);
        Assert.Equal("0", preset["cache-ram"]);
        Assert.Equal("1", preset["ctx-checkpoints"]);
        Assert.Equal("1", preset["temperature"]);
        Assert.Equal("0", preset["top-k"]);
        Assert.Equal("1", preset["top-p"]);
        Assert.Equal("0", preset["min-p"]);
        Assert.Equal("1", preset["repeat-penalty"]);
        Assert.Equal("0", preset["presence-penalty"]);
        // Both recipes pass --backend-sampling; only the 16 GB recipe caps image tokens.
        Assert.Equal("true", preset["backend-sampling"]);
        if (modelId == Iq3Xxs)
            Assert.Equal("256", preset["image-max-tokens"]);
        else
            Assert.DoesNotContain("image-max-tokens", preset.Keys);
        Assert.DoesNotContain(preset.Keys, key => key.StartsWith("spec-", StringComparison.Ordinal));
    }

    [Fact]
    public void VerifiedLaunch_UsesTheHandleResolvedProjectorPath()
    {
        using var temp = new TempDirectory("inkling2-verified-");
        var paths = new LocalAiPaths(temp.Path);
        LocalAiResolvedInstall install = Resolve(paths, Manifest(temp, Iq3Xxs, "x64", 65536));
        const string verifiedModel = @"C:\verified\Inkling-2-Mini-UD-IQ3_XXS.gguf";
        const string verifiedProjector = @"C:\verified\mmproj-Inkling-2-Mini-Q8_0.gguf";

        LlamaServerRouterLaunchPlan launch = LlamaServerRouterConfiguration.BuildForVerifiedRuntime(
            paths, install, verifiedModel, verifiedDraftModelPath: null,
            verifiedVisionProjectorPath: verifiedProjector);
        IReadOnlyDictionary<string, string> preset = ParseSection(launch.PresetContent, Iq3Xxs);

        Assert.Equal(verifiedModel, preset["model"]);
        Assert.Equal(verifiedProjector, preset["mmproj"]);
    }

    [Theory]
    [MemberData(nameof(ReceiptCases))]
    public void Receipt_ResolvesTheCatalogModelRuntimeAndRecordedProfile(string modelId, string architecture, int context)
    {
        using var temp = new TempDirectory("inkling2-receipt-");
        var paths = new LocalAiPaths(temp.Path);
        LocalAiResolvedInstall install = Resolve(paths, Manifest(temp, modelId, architecture, context));
        string expectedRuntimeId = architecture == "x64"
            ? "b13075-cuda13.5-x64"
            : "b13075-cuda13.5-arm64";

        LocalInferencePlan plan = LlamaServerRouterConfiguration.ResolveInstalledPlan(install);

        Assert.Same(LocalModelCatalog.Find(modelId), plan.Model);
        Assert.Equal(expectedRuntimeId, plan.Runtime.Id);
        Assert.Same(LlamaRuntimeCatalog.FindInstalled(expectedRuntimeId), plan.Runtime);
        Assert.Equal("llama.cpp-cuda13.5", plan.Runtime.Family);
        Assert.Equal("b13075", plan.Runtime.ReleaseTag);
        // The recorded profile is kept as is, never re-selected from the catalog.
        Assert.Equal($"ctx-{context}-q8_0", plan.Profile.Id);
        Assert.Equal(context, plan.Profile.ContextTokens);
        Assert.Equal(KvCachePrecision.Q8_0, plan.Profile.KeyCachePrecision);
        Assert.Equal(KvCachePrecision.Q8_0, plan.Profile.ValueCachePrecision);
        Assert.Equal(install.Manifest.SelectedGpuId, plan.BoundGpuStableId);
    }

    [Theory]
    [InlineData(Iq3Xxs)]
    [InlineData(Q4KXl)]
    public void Receipt_RejectsAContextOutsideInklingProfiles(string modelId)
    {
        using var temp = new TempDirectory("inkling2-unqualified-context-");
        var paths = new LocalAiPaths(temp.Path);
        LocalAiResolvedInstall install = Resolve(paths, Manifest(temp, modelId, "x64", 262144));

        InvalidDataException error = Assert.Throws<InvalidDataException>(
            () => LlamaServerRouterConfiguration.ResolveInstalledPlan(install));
        Assert.Contains("qualified catalog profile", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Iq3Xxs)]
    [InlineData(Q4KXl)]
    public void Receipt_RejectsF16KeyValueCache(string modelId)
    {
        using var temp = new TempDirectory("inkling2-unqualified-kv-");
        var paths = new LocalAiPaths(temp.Path);
        LocalAiInstallManifest manifest = Manifest(temp, modelId, "arm64", 131072) with
        {
            KeyCachePrecision = KvCachePrecision.F16,
            ValueCachePrecision = KvCachePrecision.F16,
            DraftKeyCachePrecision = KvCachePrecision.F16,
            DraftValueCachePrecision = KvCachePrecision.F16,
        };
        LocalAiResolvedInstall install = Resolve(paths, manifest);

        InvalidDataException error = Assert.Throws<InvalidDataException>(
            () => LlamaServerRouterConfiguration.ResolveInstalledPlan(install));
        Assert.Contains("qualified catalog profile", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Iq3Xxs, "x64")]
    [InlineData(Q4KXl, "arm64")]
    public void Receipt_RejectsTheStableRuntimeFamily(string modelId, string architecture)
    {
        using var temp = new TempDirectory("inkling2-stable-runtime-");
        var paths = new LocalAiPaths(temp.Path);
        LlamaRuntimeVariant stable = LlamaRuntimeCatalog.Find(ToArchitecture(architecture))!;
        Assert.NotEqual("b13075", stable.ReleaseTag);
        LocalAiInstallManifest manifest = Manifest(temp, modelId, architecture, 131072) with
        {
            EngineVersion = stable.ReleaseTag,
            RuntimeId = stable.Id,
            ExecutablePath = Path.Combine("engines", stable.Id, LlamaRuntimeCatalog.ServerExecutableName),
            RuntimeAssets = stable.Artifacts.Select(Receipt).ToImmutableArray(),
        };
        LocalAiResolvedInstall install = Resolve(paths, manifest);

        InvalidDataException error = Assert.Throws<InvalidDataException>(
            () => LlamaServerRouterConfiguration.ResolveInstalledPlan(install));
        Assert.Contains("runtime family", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => LlamaServerRouterConfiguration.Build(paths, install));
    }

    [Theory]
    [InlineData(Iq3Xxs, "Inkling 2 Mini (UD-IQ3_XXS)", 131072)]
    [InlineData(Q4KXl, "Inkling 2 Mini (UD-Q4_K_XL)", 65536)]
    public void Provider_AdvertisesVisionAndTheQwen38EffortVocabulary(string modelId, string displayName, int context)
    {
        using var temp = new TempDirectory("inkling2-provider-");
        var paths = new LocalAiPaths(temp.Path);
        LocalAiResolvedInstall install = Resolve(paths, Manifest(temp, modelId, "x64", context));

        using JsonDocument provider = JsonDocument.Parse(LocalAiGatewayProviderDefinition.BuildProviderJson(install));
        JsonElement model = provider.RootElement.GetProperty("models").EnumerateArray().Single();
        JsonElement compat = model.GetProperty("compat");
        JsonElement thinkingLevels = model.GetProperty("thinkingLevelMap");

        Assert.Equal(modelId, model.GetProperty("id").GetString());
        Assert.Equal(displayName, model.GetProperty("name").GetString());
        Assert.True(model.GetProperty("reasoning").GetBoolean());
        Assert.Equal(new[] { "text", "image" }, Strings(model.GetProperty("input")));
        Assert.Equal(context, model.GetProperty("contextWindow").GetInt32());
        Assert.Equal(context, model.GetProperty("contextTokens").GetInt32());
        Assert.True(compat.GetProperty("supportsReasoningEffort").GetBoolean());
        Assert.Equal(new[] { "none", "low", "medium", "high" }, Strings(compat.GetProperty("supportedReasoningEfforts")));
        Assert.Equal("none", compat.GetProperty("reasoningEffortMap").GetProperty("off").GetString());
        Assert.Single(compat.GetProperty("reasoningEffortMap").EnumerateObject());
        Assert.Equal(JsonValueKind.Null, thinkingLevels.GetProperty("minimal").ValueKind);
        Assert.False(thinkingLevels.TryGetProperty("high", out _));
        Assert.Single(thinkingLevels.EnumerateObject());
    }

    [Fact]
    public void LegacyProvider_OmitsEffortMetadataButKeepsImageInput()
    {
        using var temp = new TempDirectory("inkling2-legacy-provider-");
        var paths = new LocalAiPaths(temp.Path);
        LocalAiResolvedInstall install = Resolve(paths, Manifest(temp, Iq3Xxs, "arm64", 131072));

        string legacyJson = LocalAiGatewayProviderDefinition.BuildLegacyProviderJson(install);
        using JsonDocument provider = JsonDocument.Parse(legacyJson);
        JsonElement model = provider.RootElement.GetProperty("models").EnumerateArray().Single();
        JsonElement compat = model.GetProperty("compat");

        Assert.Equal(new[] { "text", "image" }, Strings(model.GetProperty("input")));
        Assert.Equal(131072, model.GetProperty("contextWindow").GetInt32());
        Assert.False(compat.TryGetProperty("supportsReasoningEffort", out _));
        Assert.False(compat.TryGetProperty("supportedReasoningEfforts", out _));
        Assert.False(compat.TryGetProperty("reasoningEffortMap", out _));
        Assert.False(model.TryGetProperty("thinkingLevelMap", out _));
        Assert.True(LocalAiGatewayProviderDefinition.MatchesLegacyProviderJson(legacyJson, install));
        Assert.False(LocalAiGatewayProviderDefinition.MatchesProviderJson(legacyJson, install));
    }

    /// <summary>Validates the receipt through the manifest store, as a launch does after loading it.</summary>
    private static LocalAiResolvedInstall Resolve(LocalAiPaths paths, LocalAiInstallManifest manifest) =>
        new LocalAiManifestStore(paths).ResolveAndValidate(manifest);

    /// <summary>A schema-5 hub-cache receipt for an Inkling model, its runtime for the architecture, and one Q8_0 profile.</summary>
    private static LocalAiInstallManifest Manifest(TempDirectory temp, string modelId, string architecture, int context)
    {
        LocalModelInfo model = LocalModelCatalog.Find(modelId)!;
        LlamaRuntimeVariant runtime = LlamaRuntimeCatalog.Find(ToArchitecture(architecture), model.RuntimeFamily)!;
        ImmutableArray<PinnedArtifact> additional = LocalModelCatalog.AdditionalArtifacts(model);
        string cache = temp.Combine("hf");
        string Snapshot(PinnedArtifact artifact)
        {
            var artifactSource = (HuggingFaceRevisionSource)artifact.Source;
            Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(cache, artifactSource.RepositoryId,
                artifactSource.RevisionSha, artifact.RelativePath, out var path, out _, out var error), error);
            return path;
        }
        var source = (HuggingFaceRevisionSource)model.Weights.Source;
        return new LocalAiInstallManifest
        {
            SchemaVersion = LocalAiInstallManifest.AdditionalAssetsSchemaVersion,
            EngineVersion = runtime.ReleaseTag,
            Architecture = architecture,
            RuntimeId = runtime.Id,
            ModelCatalogId = model.Id,
            SelectedGpuId = "GPU-01234567-89ab-cdef-0123-456789abcdef",
            ExecutablePath = Path.Combine("engines", runtime.Id, LlamaRuntimeCatalog.ServerExecutableName),
            RuntimeAssets = runtime.Artifacts.Select(Receipt).ToImmutableArray(),
            ModelPath = Path.Combine("models", model.Weights.RelativePath),
            ModelCacheRoot = cache,
            CachedModelPath = Snapshot(model.Weights),
            ModelId = source.RepositoryId + "@" + source.RevisionSha,
            ModelAlias = model.Id,
            ModelAsset = Receipt(model.Weights),
            AdditionalModelAssets = additional.Select(Receipt).ToImmutableArray(),
            AdditionalModelPaths = additional.Select(Snapshot).ToImmutableArray(),
            RequestedPort = 0,
            Endpoint = "http://127.0.0.1:28765/v1",
            ContextLength = context,
            KeyCachePrecision = KvCachePrecision.Q8_0,
            ValueCachePrecision = KvCachePrecision.Q8_0,
            DraftKeyCachePrecision = KvCachePrecision.Q8_0,
            DraftValueCachePrecision = KvCachePrecision.Q8_0,
            InstalledAtUtc = DateTimeOffset.Parse("2026-12-01T12:00:00Z"),
        };
    }

    private static LocalAiAssetReceipt Receipt(PinnedArtifact artifact) => new()
    {
        FileName = Path.GetFileName(artifact.RelativePath),
        SourceUrl = artifact.DownloadUri.AbsoluteUri,
        SizeBytes = artifact.SizeBytes,
        Sha256 = artifact.Sha256.Value,
    };

    private static RuntimeArchitecture ToArchitecture(string architecture) =>
        architecture == "x64" ? RuntimeArchitecture.X64 : RuntimeArchitecture.Arm64;

    private static string?[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(item => item.GetString()).ToArray();

    /// <summary>
    /// Parses the model's preset section into whole-line key/value pairs. A repeated key
    /// fails, so an assertion on one value cannot be satisfied by a second, conflicting line.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ParseSection(string presetContent, string modelId)
    {
        string[] lines = presetContent.Split(Environment.NewLine);
        int header = Array.IndexOf(lines, $"[{modelId}]");
        Assert.True(header >= 0, $"The preset has no [{modelId}] section.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in lines.Skip(header + 1).TakeWhile(candidate => !candidate.StartsWith('[')))
        {
            if (line.Length == 0)
                continue;
            int separator = line.IndexOf(" = ", StringComparison.Ordinal);
            Assert.True(separator > 0, $"Unexpected preset line: {line}");
            Assert.True(values.TryAdd(line[..separator], line[(separator + 3)..]), $"Duplicate preset key: {line}");
        }
        return values;
    }
}
