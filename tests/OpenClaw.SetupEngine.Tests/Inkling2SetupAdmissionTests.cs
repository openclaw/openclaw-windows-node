using System.Collections.Immutable;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.SetupEngine.Tests;

/// <summary>
/// Setup admission for Inkling 2 Mini: the hardware step picks NVIDIA's 16 GB recipe on a
/// 16 GiB discrete GPU (at the 64K fallback profile) and on the 32 GB RTX Spark (at the
/// recipe's 128K profile), both on the standard llama.cpp runtime.
/// </summary>
public class Inkling2SetupAdmissionTests
{
    private const string SparkName = "NVIDIA RTX Spark N1X";

    [Fact]
    public async Task Preflight_Selects64KInklingByDefaultOnA16GiBDiscreteGpu()
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        var context = CreateContext(config, logger, temp);
        var hardware = new HostHardwareInfo(RuntimeArchitecture.X64, 64L << 30, 48L << 30,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA GeForce RTX 5080", 16L << 30, 16L << 30,
                DriverVersion: "620.0", CudaMajorVersion: 13, StableId: "GPU-discrete")], false, AmpleDisk);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(hardware)).ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        LocalInferencePlan plan = context.LocalAiEligibility!.Plan!;
        Assert.Equal("inkling-2-mini-ud-iq3-xxs", plan.Model.Id);
        Assert.Equal(LocalInferenceModelSelectionOrigin.Default, plan.ModelSelectionOrigin);
        Assert.Equal(LlamaRuntimeCatalog.X64RuntimeId, plan.Runtime.Id);
        Assert.Equal("ctx-65536-q8_0", plan.Profile.Id);
        Assert.Equal("ctx-65536-q8_0", config.LocalAi.SelectedProfileId);
        Assert.Equal("GPU-discrete", context.LocalAiEligibility.SelectedGpu!.StableId);
    }

    [Theory]
    [InlineData(null, LocalInferenceModelSelectionOrigin.Default)]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId, LocalInferenceModelSelectionOrigin.Explicit)]
    public async Task Preflight_SelectsTheRecipeProfileOnThe32GbRtxSpark(
        string? selectedModelId, LocalInferenceModelSelectionOrigin expectedOrigin)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = selectedModelId;
        var context = CreateContext(config, logger, temp);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(Spark32Gb()))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        LocalInferencePlan plan = context.LocalAiEligibility!.Plan!;
        Assert.Equal("inkling-2-mini-ud-iq3-xxs", plan.Model.Id);
        Assert.Equal(expectedOrigin, plan.ModelSelectionOrigin);
        Assert.Equal(LlamaRuntimeCatalog.Arm64RuntimeId, plan.Runtime.Id);
        Assert.Equal("ctx-131072-q8_0", plan.Profile.Id);
        // The SKU recipe is bound to the Spark that produced it.
        Assert.Equal("GPU-spark", plan.BoundGpuStableId);
        Assert.Equal("ctx-131072-q8_0", config.LocalAi.SelectedProfileId);
    }

    // A headless --config rerun has no UI receipt hint. The stored receipt alone must exempt
    // the installed model from the fresh-install disk floor (2 x 12 GiB on a shared volume).
    [Theory]
    [InlineData(true, StepOutcome.Success)]
    [InlineData(false, StepOutcome.FailedTerminal)]
    public async Task Preflight_HeadlessRerunReusesAnInstalledReceiptOnLowDisk(bool installed, StepOutcome expected)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var model = LocalModelCatalog.Find(LocalModelCatalog.Inkling2MiniIq3XxsModelId)!;
        if (installed)
            await SaveReceiptAsync(temp, model.Id, RuntimeArchitecture.X64, "GPU-discrete", "ctx-65536-q8_0");
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = model.Id;
        var context = CreateContext(config, logger, temp);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(Discrete16GiB(LowSharedDisk)))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        if (installed)
            Assert.Equal(model.Id, context.LocalAiEligibility!.Plan!.Model.Id);
        else
            Assert.Contains(nameof(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace), result.Message);
    }

    // A headless --config rerun with no SelectedModelId keeps the installed model while it still
    // qualifies, instead of electing today's fresh default first (#1595). Each row then runs the
    // real reconciler: the receipt is reused as-is, so nothing is uninstalled or downloaded.
    //   1. 16 GiB x64, Inkling installed, 20 GiB free on a shared volume (the fresh pick is Bonsai).
    //   2. 16 GiB x64, Bonsai installed by v2026.12.8, ample disk (the fresh pick is Inkling).
    //   3. 32 GB Spark, Inkling installed at 128K, 20 GiB free on a shared volume.
    //   4. Inkling installed at 64K on the 16 GiB card, then a 24 GiB card is added: the recorded
    //      profile and GPU stay (a fresh pick would choose the 24 GiB card).
    //   5. As 4, with the config naming the installed model.
    //   6. As 1, with a receipt that records the legacy "cuda:" GPU ID; reconciliation migrates it.
    //   7. 24 GiB x64, Qwen3.8 27B installed when it was this tier's default (the fresh pick is
    //      Inkling UD-Q4_K_XL).
    [Theory]
    [InlineData("x64-16gib", LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0", true)]
    [InlineData("x64-16gib", LocalModelCatalog.Bonsai2ModelId, "ctx-8192-f16", false)]
    [InlineData("spark-32gb", LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-131072-q8_0", true)]
    [InlineData("x64-16gib+24gib", LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0", false)]
    [InlineData("x64-16gib+24gib", LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0", false, true)]
    [InlineData("x64-16gib", LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0", true, false, true)]
    [InlineData("x64-24gib", LocalModelCatalog.Qwen38_27BModelId, "ctx-65536-f16", false)]
    public async Task Preflight_HeadlessAutomaticRerunKeepsTheInstalledModel(
        string tier, string installedModelId, string installedProfileId, bool lowDisk,
        bool namesInstalledModel = false, bool legacyGpuId = false)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        bool spark = tier == "spark-32gb";
        RuntimeArchitecture architecture = spark ? RuntimeArchitecture.Arm64 : RuntimeArchitecture.X64;
        string gpuId = spark ? "GPU-spark" : "GPU-discrete";
        LocalAiInstallManifest receipt = await SaveReceiptAsync(temp, installedModelId, architecture,
            legacyGpuId ? "cuda:" + gpuId : gpuId, installedProfileId);
        var paths = new LocalAiPaths(temp.Path);
        string before = await File.ReadAllTextAsync(paths.ManifestPath);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        if (namesInstalledModel)
            config.LocalAi.SelectedModelId = installedModelId;
        var context = CreateContext(config, logger, temp);
        LocalAiDiskSpaceInfo disk = lowDisk ? LowSharedDisk : AmpleDisk;
        HostHardwareInfo hardware = tier switch
        {
            "spark-32gb" => Spark32Gb() with { LocalAiDiskSpace = disk },
            "x64-16gib+24gib" => Discrete16GiB(disk) with
            {
                Gpus = [.. Discrete16GiB(disk).Gpus, new GpuInfo(GpuVendor.Nvidia, "NVIDIA GeForce RTX 4090",
                    24L << 30, 24L << 30, DriverVersion: "620.0", CudaMajorVersion: 13, StableId: "GPU-added")],
            },
            "x64-24gib" => Discrete16GiB(disk) with
            {
                Gpus = [new GpuInfo(GpuVendor.Nvidia, "NVIDIA GeForce RTX 4090", 24L << 30, 24L << 30,
                    DriverVersion: "620.0", CudaMajorVersion: 13, StableId: "GPU-discrete")],
            },
            _ => Discrete16GiB(disk),
        };

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(hardware)).ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        LocalInferencePlan plan = context.LocalAiEligibility!.Plan!;
        Assert.Equal(installedModelId, plan.Model.Id);
        Assert.Equal(installedProfileId, plan.Profile.Id);
        Assert.Equal(installedProfileId, config.LocalAi.SelectedProfileId);
        Assert.Equal(receipt.RuntimeId, plan.Runtime.Id);
        Assert.Equal(gpuId, context.LocalAiEligibility.SelectedGpu!.StableId);

        var reconciled = await new LocalAiInstallReconciler(new ValidRuntimeInspector(), new AcceptingModelVerifier())
            .ReconcileAsync(temp.Path, plan, gpuId, CancellationToken.None);

        Assert.True(reconciled.Reused);
        Assert.Equal(receipt.ModelAsset, reconciled.ResolvedInstall!.Manifest.ModelAsset);
        if (legacyGpuId)
            Assert.Equal(gpuId, (await new LocalAiManifestStore(paths).LoadAsync())!.Manifest.SelectedGpuId);
        else
            Assert.Equal(before, await File.ReadAllTextAsync(paths.ManifestPath));
    }

    // Without a managed install the same automatic run picks the fresh default: Inkling on both tiers.
    [Theory]
    [InlineData(false, "ctx-65536-q8_0")]
    [InlineData(true, "ctx-131072-q8_0")]
    public async Task Preflight_HeadlessAutomaticFreshInstallPicksInkling(bool spark, string expectedProfileId)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        var context = CreateContext(config, logger, temp);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(spark ? Spark32Gb() : Discrete16GiB(AmpleDisk)))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, context.LocalAiEligibility!.Plan!.Model.Id);
        Assert.Equal(expectedProfileId, context.LocalAiEligibility.Plan.Profile.Id);
    }

    /// <summary>
    /// Saves the hub-cache receipt setup writes for a catalog model (the same fields and schema
    /// <c>LocalAiManifestFactory</c> produces, unchanged since v2026.12.8) and returns it.
    /// </summary>
    private static async Task<LocalAiInstallManifest> SaveReceiptAsync(TempDirectory temp, string modelId,
        RuntimeArchitecture architecture, string gpuId, string profileId)
    {
        var model = LocalModelCatalog.Find(modelId)!;
        var profile = LocalModelCatalog.FindProfile(model, profileId)!;
        var runtime = LlamaRuntimeCatalog.Find(architecture, model.RuntimeFamily)!;
        var additional = LocalModelCatalog.AdditionalArtifacts(model);
        var source = (HuggingFaceRevisionSource)model.Weights.Source;
        var paths = new LocalAiPaths(temp.Path);
        Assert.True(LocalAiPathPolicy.TryResolve(temp.Path, LlamaRuntimeInstaller.Component(runtime),
            out var setupPaths, out var pathError), pathError);
        string cache = Path.Combine(temp.Path, "hf");
        string Snapshot(PinnedArtifact artifact)
        {
            var origin = (HuggingFaceRevisionSource)artifact.Source;
            Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(cache, origin.RepositoryId, origin.RevisionSha,
                artifact.RelativePath, out var path, out _, out var error), error);
            return path;
        }
        static LocalAiAssetReceipt Asset(PinnedArtifact artifact) => new()
        {
            FileName = Path.GetFileName(artifact.RelativePath), SourceUrl = artifact.DownloadUri.AbsoluteUri,
            SizeBytes = artifact.SizeBytes, Sha256 = artifact.Sha256.Value,
        };
        var receipt = new LocalAiInstallManifest
        {
            SchemaVersion = additional.IsEmpty
                ? LocalAiInstallManifest.HubCacheReceiptSchemaVersion
                : LocalAiInstallManifest.AdditionalAssetsSchemaVersion,
            Architecture = architecture == RuntimeArchitecture.Arm64 ? "arm64" : "x64",
            EngineVersion = runtime.ReleaseTag, RuntimeId = runtime.Id,
            ModelCatalogId = model.Id, ModelAlias = model.Id, SelectedGpuId = gpuId,
            ExecutablePath = Path.GetRelativePath(paths.RootDirectory,
                Path.Combine(setupPaths.InstallDirectory, LlamaRuntimeCatalog.ServerExecutableName)),
            RuntimeAssets = runtime.Artifacts.Select(Asset).ToImmutableArray(),
            ModelPath = Path.Combine("models", model.Weights.RelativePath),
            ModelId = source.RepositoryId + "@" + source.RevisionSha, ModelAsset = Asset(model.Weights),
            ModelCacheRoot = cache, CachedModelPath = Snapshot(model.Weights),
            AdditionalModelAssets = additional.IsEmpty ? default : additional.Select(Asset).ToImmutableArray(),
            AdditionalModelPaths = additional.IsEmpty ? default : additional.Select(Snapshot).ToImmutableArray(),
            ContextLength = profile.ContextTokens, KeyCachePrecision = profile.KeyCachePrecision,
            ValueCachePrecision = profile.ValueCachePrecision, DraftKeyCachePrecision = profile.DraftKeyCachePrecision,
            DraftValueCachePrecision = profile.DraftValueCachePrecision,
        };
        await new LocalAiManifestStore(paths).SaveAsync(receipt);
        return receipt;
    }

    private static SetupContext CreateContext(SetupConfig config, SetupLogger logger, TempDirectory temp) =>
        new(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, temp.Path);

    /// <summary>An x64 PC with a 16 GiB discrete GPU and the given Local AI disk space.</summary>
    private static HostHardwareInfo Discrete16GiB(LocalAiDiskSpaceInfo disk) =>
        new(RuntimeArchitecture.X64, 64L << 30, 48L << 30,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA GeForce RTX 5080", 16L << 30, 16L << 30,
                DriverVersion: "620.0", CudaMajorVersion: 13, StableId: "GPU-discrete")], false, disk);

    // Below the Inkling fresh-install floor (2 x 12 GiB when the cache and app data share a volume).
    private static LocalAiDiskSpaceInfo LowSharedDisk => new(20L << 30, 20L << 30, SharesVolume: true);

    /// <summary>The 32 GB RTX Spark SKU: about 30 GiB of CUDA-visible unified memory.</summary>
    private static HostHardwareInfo Spark32Gb() =>
        new(RuntimeArchitecture.Arm64, 32L << 30, 20L << 30,
            [new GpuInfo(GpuVendor.Nvidia, SparkName, 30L << 30, 28L << 30,
                CudaMajorVersion: 13, StableId: "GPU-spark")], false, AmpleDisk);

    // The Inkling recipes need free disk for a fresh install; only the GPU decides here.
    private static LocalAiDiskSpaceInfo AmpleDisk => new(500L << 30, 500L << 30, false);

    private sealed class FixedProbe(HostHardwareInfo hardware) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe() => hardware;
    }

    private sealed class ValidRuntimeInspector : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(string installDirectory, LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken) => Task.FromResult(new LlamaRuntimeInspection(true, null));
    }

    private sealed class AcceptingModelVerifier : ILocalAiModelFileVerifier
    {
        public Task<bool> VerifyActiveAsync(LocalAiResolvedInstall install, PinnedArtifact artifact,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> VerifyLegacyCompatibilityAsync(LocalAiResolvedInstall install, LocalAiPaths paths,
            PinnedArtifact artifact, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> VerifyAdditionalAssetAsync(LocalAiResolvedInstall install, string cachedAssetPath,
            PinnedArtifact artifact, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
