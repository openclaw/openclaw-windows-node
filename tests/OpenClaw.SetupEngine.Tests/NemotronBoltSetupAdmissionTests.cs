using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using OpenClaw.Connection.LocalAi;
using System.Collections.Immutable;
using RuntimeArchitecture = System.Runtime.InteropServices.Architecture;

namespace OpenClaw.SetupEngine.Tests;

public class NemotronBoltSetupAdmissionTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(null)]
    public async Task Preflight_RejectsBoltWithoutCurrent128KFitAndPreservesSelection(long? commit)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = LocalModelCatalog.NemotronBoltModelId;
        config.LocalAi.SelectedProfileId = "ctx-262144-q8_0-draft-f16";
        var context = new SetupContext(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, temp.Path);
        var hardware = new HostHardwareInfo(RuntimeArchitecture.Arm64, 48L << 30, 32L << 30,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA RTX Spark N1X", 48L << 30, 48L << 30,
                CudaMajorVersion: 13, StableId: "GPU-spark")], false)
            { AvailableCommitMemoryBytes = commit };

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(hardware)).ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.FailedTerminal, result.Outcome);
        Assert.Equal(LocalModelCatalog.NemotronBoltModelId, config.LocalAi.SelectedModelId);
        Assert.Equal("ctx-262144-q8_0-draft-f16", config.LocalAi.SelectedProfileId);
        Assert.False(Directory.Exists(new OpenClaw.Connection.LocalAi.LocalAiPaths(temp.Path).RootDirectory));
    }

    private sealed class FixedProbe(HostHardwareInfo hardware) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe() => hardware;
    }

    private sealed class DestinationProbe(string runtimeDirectory, long runtimeGiB) : IHostHardwareProbe
    {
        // The default data directory shares the roomy cache volume.
        public HostHardwareInfo Probe() => Discrete(false, 16) with
        {
            LocalAiDiskSpace = new(100L << 30, 100L << 30, SharesVolume: true),
        };

        public HostHardwareInfo Probe(string? localDataDir) => localDataDir == runtimeDirectory
            ? Probe() with { LocalAiDiskSpace = new(runtimeGiB << 30, 100L << 30, SharesVolume: false) }
            : Probe();
    }

    [Theory]
    [InlineData(12, StepOutcome.FailedTerminal)]
    [InlineData(13, StepOutcome.Success)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Preflight_ChecksTheRuntimeVolumeSelectedByLocalDataDir(long runtimeGiB, StepOutcome expected)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        string destination = Path.Combine(temp.Path, "runtime");
        Assert.True(Program.TryParseArguments(["--local-data-dir", destination], out var args, out var error), error);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = LocalModelCatalog.Inkling2MiniIq3XxsModelId;
        var context = new SetupContext(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, args.GetValue("--local-data-dir"));

        var result = await new PreflightLocalAiHardwareStep(new DestinationProbe(destination, runtimeGiB))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(13L << 30, context.LocalAiEligibility!.RequiredDiskBytes);
        if (expected == StepOutcome.FailedTerminal)
        {
            Assert.Equal(LocalInferenceEligibilityFailureCode.InsufficientDiskSpace, context.LocalAiEligibility.FailureCode);
            Assert.Contains("13 GiB free on the runtime volume", result.Message);
            Assert.DoesNotContain(destination, result.Message);
        }
        Assert.False(Directory.Exists(destination));
    }

    [Theory]
    [InlineData(262144, 131072, StepOutcome.FailedTerminal, false, true)]
    [InlineData(131072, 262144, StepOutcome.Success, false, true)]
    [InlineData(262144, 131072, StepOutcome.FailedTerminal, true, true)]
    [InlineData(131072, 262144, StepOutcome.Success, true, true)]
    [InlineData(262144, 131072, StepOutcome.FailedTerminal, false, false)]
    [InlineData(131072, 262144, StepOutcome.Success, false, false)]
    [InlineData(262144, 131072, StepOutcome.FailedTerminal, true, false)]
    [InlineData(131072, 262144, StepOutcome.Success, true, false)]
    [InlineData(262144, 262144, StepOutcome.Success, true, false)]
    public async Task InstalledReceipt_KeepsItsProfileAcrossMemoryChanges(int installedContext,
        int fittingContext, StepOutcome expected, bool prerelease, bool withUiReceiptMarker)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        var model = LocalModelCatalog.Find(LocalModelCatalog.NemotronBoltModelId)!;
        var weights = prerelease ? NemotronBoltPrereleaseFixture.Weights : model.Weights;
        var draft = prerelease ? NemotronBoltPrereleaseFixture.DraftWeights : model.Recipe.DraftWeights!;
        // Prerelease receipts predate the vision projector and stay drafter-only.
        var additional = prerelease ? ImmutableArray.Create(draft) : LocalModelCatalog.AdditionalArtifacts(model);
        var runtime = LlamaRuntimeCatalog.Find(RuntimeArchitecture.Arm64, model.RuntimeFamily)!;
        var profile = LocalModelCatalog.GetProfiles(model).Single(p => p.ContextTokens == installedContext);
        var source = (HuggingFaceRevisionSource)weights.Source;
        string cache = Path.Combine(temp.Path, "hf");
        string Snapshot(PinnedArtifact artifact)
        {
            var origin = (HuggingFaceRevisionSource)artifact.Source;
            Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(cache, origin.RepositoryId, origin.RevisionSha,
                artifact.RelativePath, out var path, out _, out var error), error);
            return path;
        }
        static LocalAiAssetReceipt Receipt(PinnedArtifact artifact) => new()
        {
            FileName = Path.GetFileName(artifact.RelativePath), SourceUrl = artifact.DownloadUri.AbsoluteUri,
            SizeBytes = artifact.SizeBytes, Sha256 = artifact.Sha256.Value,
        };
        var paths = new LocalAiPaths(temp.Path);
        Assert.True(LocalAiPathPolicy.TryResolve(temp.Path, LlamaRuntimeInstaller.Component(runtime),
            out var setupPaths, out var pathError), pathError);
        var manifest = new LocalAiInstallManifest
        {
            SchemaVersion = LocalAiInstallManifest.AdditionalAssetsSchemaVersion,
            Architecture = "arm64", EngineVersion = runtime.ReleaseTag, RuntimeId = runtime.Id,
            ModelCatalogId = model.Id, ModelAlias = model.Id, SelectedGpuId = "GPU-spark",
            ExecutablePath = Path.GetRelativePath(paths.RootDirectory,
                Path.Combine(setupPaths.InstallDirectory, LlamaRuntimeCatalog.ServerExecutableName)),
            RuntimeAssets = runtime.Artifacts.Select(Receipt).ToImmutableArray(),
            ModelPath = Path.Combine("models", weights.RelativePath),
            ModelId = source.RepositoryId + "@" + source.RevisionSha, ModelAsset = Receipt(weights),
            ModelCacheRoot = cache, CachedModelPath = Snapshot(weights),
            AdditionalModelAssets = additional.Select(Receipt).ToImmutableArray(),
            AdditionalModelPaths = additional.Select(Snapshot).ToImmutableArray(),
            ContextLength = installedContext, KeyCachePrecision = profile.KeyCachePrecision,
            ValueCachePrecision = profile.ValueCachePrecision, DraftKeyCachePrecision = profile.DraftKeyCachePrecision,
            DraftValueCachePrecision = profile.DraftValueCachePrecision,
        };
        await new LocalAiManifestStore(paths).SaveAsync(manifest);
        string before = await File.ReadAllTextAsync(paths.ManifestPath);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = model.Id;
        if (withUiReceiptMarker)
            config.LocalAi.InstalledReceiptModelId = model.Id;
        config.LocalAi.SelectedProfileId = profile.Id;
        var context = new SetupContext(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, temp.Path);
        var fitting = LocalModelCatalog.GetProfiles(model).Single(p => p.ContextTokens == fittingContext);
        var hardware = new HostHardwareInfo(RuntimeArchitecture.Arm64, 48L << 30, 32L << 30,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA RTX Spark N1X", 48L << 30, 48L << 30,
                CudaMajorVersion: 13, StableId: "GPU-spark")], false)
            { AvailableCommitMemoryBytes = LocalInferenceEligibility.GetRequiredMemoryBytes(model, fitting) };

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(hardware)).ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(profile.Id, context.LocalAiEligibility!.Plan!.Profile.Id);
        Assert.Equal(weights, context.LocalAiEligibility.Plan.Model.Weights);
        Assert.Equal(draft, context.LocalAiEligibility.Plan.Model.Recipe.DraftWeights);
        Assert.Equal(profile.Id, config.LocalAi.SelectedProfileId);

        if (expected == StepOutcome.Success)
        {
            var recovery = await new LocalAiInstallReconciler(new IncompleteRuntimeInspector(),
                    new AcceptingModelVerifier())
                .ReconcileAsync(temp.Path, context.LocalAiEligibility.Plan, "GPU-spark", CancellationToken.None,
                    allowIncompleteInstallation: true);

            Assert.False(recovery.Reused);
            Assert.Null(recovery.RuntimeInstall);
            Assert.Equal(manifest.ModelAsset, recovery.OriginalInstall!.Manifest.ModelAsset);
            Assert.Equal(manifest.CachedModelPath, recovery.ModelInstall!.ModelPath);
            Assert.Equal(manifest.AdditionalModelPathsOrEmpty,
                recovery.AdditionalModelInstalls!.Value.Select(install => install.ModelPath));
        }

        Assert.Equal(before, await File.ReadAllTextAsync(paths.ManifestPath));
    }

    // A headless --config rerun has no UI receipt hint. The stored receipt alone exempts the
    // installed model from the fresh-install disk floor (2 x 12 GiB for Inkling 2 Mini UD-IQ3_XXS
    // on a shared volume), and a config naming another model still gets that model.
    [Theory]
    [InlineData(true, LocalModelCatalog.Inkling2MiniIq3XxsModelId, StepOutcome.Success)]
    [InlineData(false, LocalModelCatalog.Inkling2MiniIq3XxsModelId, StepOutcome.FailedTerminal)]
    [InlineData(true, LocalModelCatalog.Bonsai2ModelId, StepOutcome.Success)]
    public async Task Preflight_HeadlessRerunOnLowDiskExemptsOnlyTheInstalledReceipt(
        bool inklingInstalled, string selectedModelId, StepOutcome expected)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        if (inklingInstalled)
            await SaveReceiptAsync(temp, LocalModelCatalog.Inkling2MiniIq3XxsModelId, "GPU-discrete", "ctx-65536-q8_0");
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = selectedModelId;
        var context = new SetupContext(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, temp.Path);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(Discrete(true, 16)))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        if (expected == StepOutcome.Success)
            Assert.Equal(selectedModelId, context.LocalAiEligibility!.Plan!.Model.Id);
        else
            Assert.Equal("InsufficientDiskSpace: Local AI needs 24 GiB free for the runtime and model cache together.", result.Message);
    }

    // A headless --config rerun (no UI receipt hint) that leaves the pick to setup, or names the
    // installed model, keeps the installed model on its recorded profile and GPU while they still
    // qualify, instead of electing today's fresh default (#1595); the real reconciler then reuses
    // the receipt. Rows: Inkling on low disk (the receipt is exempt from the fresh-install floor);
    // a 24 GiB card added beside the 16 GiB one, named; a legacy "cuda:" GPU ID, which
    // reconciliation migrates; Qwen3.8 27B, the former 24 GiB default (the fresh pick is Inkling).
    [Theory]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0", 16, 0, true, false, false)]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0", 16, 24, false, true, false)]
    [InlineData(LocalModelCatalog.Inkling2MiniIq3XxsModelId, "ctx-65536-q8_0", 16, 0, true, false, true)]
    [InlineData(LocalModelCatalog.Qwen38_27BModelId, "ctx-65536-f16", 24, 0, false, false, false)]
    public async Task Preflight_HeadlessRerunKeepsTheInstalledModel(string installedModelId, string installedProfileId,
        long gpuGiB, long addedGpuGiB, bool lowDisk, bool namesInstalledModel, bool legacyGpuId)
    {
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        LocalAiInstallManifest receipt = await SaveReceiptAsync(temp, installedModelId,
            legacyGpuId ? "cuda:GPU-discrete" : "GPU-discrete", installedProfileId);
        var paths = new LocalAiPaths(temp.Path);
        string before = await File.ReadAllTextAsync(paths.ManifestPath);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        if (namesInstalledModel)
            config.LocalAi.SelectedModelId = installedModelId;
        var context = new SetupContext(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, temp.Path);
        HostHardwareInfo hardware = addedGpuGiB > 0 ? Discrete(lowDisk, gpuGiB, addedGpuGiB) : Discrete(lowDisk, gpuGiB);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(hardware)).ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        LocalInferencePlan plan = context.LocalAiEligibility!.Plan!;
        Assert.Equal(installedModelId, plan.Model.Id);
        Assert.Equal(installedProfileId, plan.Profile.Id);
        Assert.Equal(installedProfileId, config.LocalAi.SelectedProfileId);
        Assert.Equal(receipt.RuntimeId, plan.Runtime.Id);
        Assert.Equal("GPU-discrete", context.LocalAiEligibility.SelectedGpu!.StableId);

        var reconciled = await new LocalAiInstallReconciler(new ValidRuntimeInspector(), new AcceptingModelVerifier())
            .ReconcileAsync(temp.Path, plan, "GPU-discrete", CancellationToken.None);

        Assert.True(reconciled.Reused);
        Assert.Equal(receipt.ModelAsset, reconciled.ResolvedInstall!.Manifest.ModelAsset);
        if (legacyGpuId)
            Assert.Equal("GPU-discrete", (await new LocalAiManifestStore(paths).LoadAsync())!.Manifest.SelectedGpuId);
        else
            Assert.Equal(before, await File.ReadAllTextAsync(paths.ManifestPath));
    }

    // v2026.12.11 to v2026.12.14 installed Qwen4 with the Q8_0 MTP head; new installs get the Q4_0
    // head. Repairing such an install keeps its own head, profile and GPU, whether setup was
    // started headless or by the wizard, which names the installed model in its receipt hint.
    // On this 96 GiB card a fresh pick would be the UD-Q4_K_M recipe instead.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preflight_RepairKeepsQwen4OnItsEarlierDraftHead(bool wizardHint)
    {
        const string earlierDraft = "mtp-Qwen4-35B-A3B-Q8_0.gguf";
        using var temp = new TempDirectory();
        using var logger = new SetupLogger(filePath: null, LogLevel.Trace);
        LocalModelInfo current = LocalModelCatalog.Find(LocalModelCatalog.Qwen4_35BModelId)!;
        LocalModelInfo installed = LocalModelCatalog.FindInstalled(
            current.Id, current.Weights.DownloadUri.AbsoluteUri, [earlierDraft])!;
        LocalAiInstallManifest receipt = await SaveReceiptAsync(
            temp, current.Id, "GPU-discrete", "ctx-262144-f16", installed);
        Assert.Equal(earlierDraft, receipt.AdditionalModelAssetsOrEmpty[0].FileName);
        var paths = new LocalAiPaths(temp.Path);
        string before = await File.ReadAllTextAsync(paths.ManifestPath);
        var config = new SetupConfig();
        config.LocalAi.Enabled = true;
        config.LocalAi.SelectedModelId = current.Id;
        if (wizardHint)
            config.LocalAi.InstalledReceiptModelId = current.Id;
        var context = new SetupContext(config, logger, new TransactionJournal(filePath: null),
            new CommandRunner(logger), CancellationToken.None, temp.Path, temp.Path);

        var result = await new PreflightLocalAiHardwareStep(new FixedProbe(Discrete(false, 96)))
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        LocalInferencePlan plan = context.LocalAiEligibility!.Plan!;
        Assert.Equal(current.Id, plan.Model.Id);
        Assert.Equal(earlierDraft, plan.Model.Recipe.DraftWeights!.RelativePath);
        Assert.Equal("ctx-262144-f16", plan.Profile.Id);

        var reconciled = await new LocalAiInstallReconciler(new ValidRuntimeInspector(), new AcceptingModelVerifier())
            .ReconcileAsync(temp.Path, plan, "GPU-discrete", CancellationToken.None);

        Assert.True(reconciled.Reused);
        Assert.Equal(before, await File.ReadAllTextAsync(paths.ManifestPath));
    }

    /// <summary>An x64 PC whose first GPU is "GPU-discrete"; low disk is 20 GiB on a shared volume.</summary>
    private static HostHardwareInfo Discrete(bool lowDisk, params long[] gpuGiB) =>
        new(RuntimeArchitecture.X64, 64L << 30, 48L << 30,
            [.. gpuGiB.Select((gib, index) => new GpuInfo(GpuVendor.Nvidia, "NVIDIA GeForce RTX", gib << 30, gib << 30,
                DriverVersion: "620.0", CudaMajorVersion: 13, StableId: index == 0 ? "GPU-discrete" : "GPU-added"))],
            false, lowDisk
                ? new LocalAiDiskSpaceInfo(20L << 30, 20L << 30, SharesVolume: true)
                : new LocalAiDiskSpaceInfo(500L << 30, 500L << 30, false));

    /// <summary>Saves the x64 hub-cache receipt setup writes for a catalog model and returns it.</summary>
    private static async Task<LocalAiInstallManifest> SaveReceiptAsync(TempDirectory temp, string modelId,
        string gpuId, string profileId, LocalModelInfo? installedModel = null)
    {
        var model = installedModel ?? LocalModelCatalog.Find(modelId)!;
        var profile = LocalModelCatalog.FindProfile(model, profileId)!;
        var runtime = LlamaRuntimeCatalog.Find(RuntimeArchitecture.X64, model.RuntimeFamily)!;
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
        static LocalAiAssetReceipt Receipt(PinnedArtifact artifact) => new()
        {
            FileName = Path.GetFileName(artifact.RelativePath), SourceUrl = artifact.DownloadUri.AbsoluteUri,
            SizeBytes = artifact.SizeBytes, Sha256 = artifact.Sha256.Value,
        };
        var receipt = new LocalAiInstallManifest
        {
            SchemaVersion = additional.IsEmpty
                ? LocalAiInstallManifest.HubCacheReceiptSchemaVersion
                : LocalAiInstallManifest.AdditionalAssetsSchemaVersion,
            Architecture = "x64", EngineVersion = runtime.ReleaseTag, RuntimeId = runtime.Id,
            ModelCatalogId = model.Id, ModelAlias = model.Id, SelectedGpuId = gpuId,
            ExecutablePath = Path.GetRelativePath(paths.RootDirectory,
                Path.Combine(setupPaths.InstallDirectory, LlamaRuntimeCatalog.ServerExecutableName)),
            RuntimeAssets = runtime.Artifacts.Select(Receipt).ToImmutableArray(),
            ModelPath = Path.Combine("models", model.Weights.RelativePath),
            ModelId = source.RepositoryId + "@" + source.RevisionSha, ModelAsset = Receipt(model.Weights),
            ModelCacheRoot = cache, CachedModelPath = Snapshot(model.Weights),
            AdditionalModelAssets = additional.IsEmpty ? default : additional.Select(Receipt).ToImmutableArray(),
            AdditionalModelPaths = additional.IsEmpty ? default : additional.Select(Snapshot).ToImmutableArray(),
            ContextLength = profile.ContextTokens, KeyCachePrecision = profile.KeyCachePrecision,
            ValueCachePrecision = profile.ValueCachePrecision, DraftKeyCachePrecision = profile.DraftKeyCachePrecision,
            DraftValueCachePrecision = profile.DraftValueCachePrecision,
        };
        await new LocalAiManifestStore(paths).SaveAsync(receipt);
        return receipt;
    }

    private sealed class ValidRuntimeInspector : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(string installDirectory, LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken) => Task.FromResult(new LlamaRuntimeInspection(true, null));
    }

    private sealed class IncompleteRuntimeInspector : ILlamaRuntimeInspector
    {
        public Task<LlamaRuntimeInspection> InspectAsync(string installDirectory, LlamaRuntimeVariant runtime,
            CancellationToken cancellationToken) => Task.FromResult(new LlamaRuntimeInspection(false, "Missing runtime"));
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
