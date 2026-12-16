// <summary>
// Reconciles the saved Local AI installation receipt with the current catalog and files. It reuses
// only verified assets, repairs eligible incomplete assets, and retains the original receipt for rollback.
// Usage:
//   var result = await reconciler.ReconcileAsync(dataDir, plan, gpuId, cancellationToken);
//   // result.ResolvedInstall is null when no compatible managed installation can be reused.
// </summary>

using System.Collections.Immutable;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.SetupEngine;

internal sealed record LocalAiReconcileResult(
    bool Reused,
    LocalAiResolvedInstall? ResolvedInstall,
    LlamaRuntimeInstallResult? RuntimeInstall,
    HuggingFaceModelInstallResult? ModelInstall,
    LocalAiResolvedInstall? OriginalInstall = null,
    ImmutableArray<HuggingFaceAdditionalAssetInstallResult>? AdditionalModelInstalls = null)
{
    public static LocalAiReconcileResult NotInstalled { get; } =
        new(false, null, null, null);
}

/// <summary>Verifies receipt-owned model files before reconciliation reuses them.</summary>
internal interface ILocalAiModelFileVerifier
{
    /// <summary>Verifies the active cached model artifact named by an installation receipt.</summary>
    Task<bool> VerifyActiveAsync(
        LocalAiResolvedInstall install,
        PinnedArtifact artifact,
        CancellationToken cancellationToken);

    /// <summary>Verifies the legacy compatibility copy required by older Local AI receipts.</summary>
    Task<bool> VerifyLegacyCompatibilityAsync(
        LocalAiResolvedInstall install,
        LocalAiPaths paths,
        PinnedArtifact artifact,
        CancellationToken cancellationToken);

    /// <summary>
    /// Verifies one schema-5 additional model asset (a DFlash draft checkpoint)
    /// still matches its pinned receipt in the
    /// shared hub cache. Additional assets have no legacy app-owned copy, so
    /// unlike <see cref="VerifyActiveAsync"/> there is no separate schema-3 path.
    /// </summary>
    Task<bool> VerifyAdditionalAssetAsync(
        LocalAiResolvedInstall install,
        string cachedAssetPath,
        PinnedArtifact artifact,
        CancellationToken cancellationToken);
}

/// <summary>Verifies Local AI model receipt paths without mutating installation state.</summary>
internal sealed class LocalAiModelFileVerifier : ILocalAiModelFileVerifier
{
    /// <summary>Verifies the active cached model artifact.</summary>
    public async Task<bool> VerifyActiveAsync(
        LocalAiResolvedInstall install,
        PinnedArtifact artifact,
        CancellationToken cancellationToken)
    {
        if (!install.Manifest.UsesHubCache)
        {
            if (!File.Exists(install.ModelPath))
                return false;
            return await HuggingFaceModelInstaller
                .VerifyFileAsync(install.ModelPath, artifact, cancellationToken)
                .ConfigureAwait(false);
        }

        await using FileStream? verified =
            await HuggingFaceHubCache.TryOpenVerifiedCacheFileAsync(
                    install.Manifest.ModelCacheRoot!,
                    install.ModelPath,
                    artifact.SizeBytes,
                    artifact.Sha256,
                    progress: null,
                    cancellationToken)
                .ConfigureAwait(false);
        return verified is not null;
    }

    /// <summary>Verifies the receipt's legacy compatibility model copy.</summary>
    public Task<bool> VerifyLegacyCompatibilityAsync(
        LocalAiResolvedInstall install,
        LocalAiPaths paths,
        PinnedArtifact artifact,
        CancellationToken cancellationToken)
    {
        if (!install.Manifest.UsesHubCache)
            return Task.FromResult(true);

        string legacyModelPath = paths.ResolveContainedPath(
            install.Manifest.ModelPath,
            nameof(install.Manifest.ModelPath));
        if (!File.Exists(legacyModelPath))
            return Task.FromResult(false);
        return HuggingFaceModelInstaller.VerifyFileAsync(
            legacyModelPath,
            artifact,
            cancellationToken);
    }

    /// <summary>Verifies a cached additional recipe asset against its pinned receipt.</summary>
    public async Task<bool> VerifyAdditionalAssetAsync(
        LocalAiResolvedInstall install,
        string cachedAssetPath,
        PinnedArtifact artifact,
        CancellationToken cancellationToken)
    {
        await using FileStream? verified =
            await HuggingFaceHubCache.TryOpenVerifiedCacheFileAsync(
                    install.Manifest.ModelCacheRoot!,
                    cachedAssetPath,
                    artifact.SizeBytes,
                    artifact.Sha256,
                    progress: null,
                    cancellationToken)
                .ConfigureAwait(false);
        return verified is not null;
    }
}

/// <summary>
/// Reuses an installation only when its manifest, runtime, and model still match
/// the selected immutable recipe. A structurally incomplete runtime is reacquired
/// from its pinned archives while the verified model and rollback receipt are retained.
/// Recovery mode additionally permits repair of incomplete model assets.
/// </summary>
internal sealed class LocalAiInstallReconciler
{
    private readonly ILlamaRuntimeInspector _runtimeInspector;
    private readonly ILocalAiModelFileVerifier _modelVerifier;
    private readonly Func<string> _cacheRootResolver;
    private readonly LocalAiVcRuntimeStager? _vcRuntimeStager;

    public LocalAiInstallReconciler()
        : this(
            new WindowsLlamaRuntimeInspector(),
            new LocalAiModelFileVerifier(),
            HuggingFaceHubCache.ResolveCacheRoot,
            new LocalAiVcRuntimeStager(AppContext.BaseDirectory))
    {
    }

    internal LocalAiInstallReconciler(
        ILlamaRuntimeInspector runtimeInspector,
        ILocalAiModelFileVerifier modelVerifier,
        Func<string>? cacheRootResolver = null,
        LocalAiVcRuntimeStager? vcRuntimeStager = null)
    {
        _runtimeInspector = runtimeInspector ?? throw new ArgumentNullException(nameof(runtimeInspector));
        _modelVerifier = modelVerifier ?? throw new ArgumentNullException(nameof(modelVerifier));
        _cacheRootResolver = cacheRootResolver ?? HuggingFaceHubCache.ResolveCacheRoot;
        _vcRuntimeStager = vcRuntimeStager;
    }

    /// <summary>Reconciles a selected plan with a receipt and returns verified reuse or repair state.</summary>
    public async Task<LocalAiReconcileResult> ReconcileAsync(
        string localDataDirectory,
        LocalInferencePlan plan,
        string selectedGpuId,
        CancellationToken cancellationToken,
        IProgress<LocalAiModelMigrationProgress>? migrationProgress = null,
        bool allowIncompleteInstallation = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localDataDirectory);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedGpuId);

        var paths = new LocalAiPaths(localDataDirectory);
        var manifestStore = new LocalAiManifestStore(paths);
        LocalAiResolvedInstall? install = await manifestStore
            .LoadAsync(cancellationToken)
            .ConfigureAwait(false);
        if (install is null)
            return LocalAiReconcileResult.NotInstalled;
        LocalAiResolvedInstall originalInstall = install;
        bool runtimeUpgradePending = ValidateRecipeMatch(install, plan, selectedGpuId, localDataDirectory);

        bool migrateLegacyGpuId =
            !string.Equals(install.Manifest.SelectedGpuId, selectedGpuId, StringComparison.Ordinal) &&
            GpuIdsMatch(install.Manifest.SelectedGpuId, selectedGpuId);

        string runtimeDirectory = Path.GetDirectoryName(install.ExecutablePath)!;
        LlamaRuntimeInspection? stagingFailure = null;
        try
        {
            if (!runtimeUpgradePending)
                _vcRuntimeStager?.Stage(runtimeDirectory);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            stagingFailure = new LlamaRuntimeInspection(
                false,
                $"The app-local Visual C++ runtime could not be staged for llama-server: {exception.Message}");
        }
        LlamaRuntimeInspection inspection = stagingFailure ?? await _runtimeInspector
            .InspectAsync(runtimeDirectory, plan.Runtime, cancellationToken)
            .ConfigureAwait(false);
        bool activeModelIsValid = await _modelVerifier
            .VerifyActiveAsync(install, plan.Model.Weights, cancellationToken)
            .ConfigureAwait(false);
        bool legacyModelIsValid = activeModelIsValid && await _modelVerifier
            .VerifyLegacyCompatibilityAsync(
                install,
                paths,
                plan.Model.Weights,
                cancellationToken)
            .ConfigureAwait(false);
        bool additionalAssetsAreValid = activeModelIsValid && await VerifyAdditionalAssetsAsync(
                install,
                plan.Model,
                cancellationToken)
            .ConfigureAwait(false);
        bool modelIsValid = activeModelIsValid && legacyModelIsValid && additionalAssetsAreValid;
        if (runtimeUpgradePending)
        {
            if (modelIsValid)
            {
                install = await MigrateLegacyModelAsync(
                        install,
                        paths,
                        localDataDirectory,
                        plan,
                        selectedGpuId,
                        migrationProgress,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            // The catalog moved to a newer pinned runtime. Drop only the runtime so the
            // acquirer installs the new one, and keep the verified model and its extra
            // assets so an upgrade does not re-download tens of GB. OriginalInstall lets
            // the manifest step replace the existing receipt in place.
            return new LocalAiReconcileResult(
                Reused: false,
                ResolvedInstall: null,
                RuntimeInstall: null,
                ModelInstall: modelIsValid ? CreateModelInstall(install, localDataDirectory) : null,
                OriginalInstall: originalInstall,
                AdditionalModelInstalls: modelIsValid ? CreateAdditionalModelInstalls(install) : null);
        }

        if (!inspection.IsValid && modelIsValid)
        {
            install = await MigrateLegacyModelAsync(
                    install,
                    paths,
                    localDataDirectory,
                    plan,
                    selectedGpuId,
                    migrationProgress,
                    cancellationToken)
                .ConfigureAwait(false);

            // A structurally incomplete runtime is safe to reacquire from the pinned
            // archives without forcing the user to uninstall or re-download a verified
            // model. Retain the receipt as the rollback baseline until the replacement
            // runtime has been persisted successfully.
            return new LocalAiReconcileResult(
                Reused: false,
                ResolvedInstall: null,
                RuntimeInstall: null,
                ModelInstall: CreateModelInstall(install, localDataDirectory),
                OriginalInstall: originalInstall,
                AdditionalModelInstalls: CreateAdditionalModelInstalls(install));
        }

        if (!modelIsValid)
        {
            if (!allowIncompleteInstallation)
            {
                throw new InvalidDataException(
                    "The managed Local AI model no longer matches its pinned size and SHA-256 digest.");
            }

            return new LocalAiReconcileResult(
                Reused: false,
                ResolvedInstall: null,
                RuntimeInstall: inspection.IsValid ? CreateRuntimeInstall(install) : null,
                ModelInstall: null,
                OriginalInstall: originalInstall,
                AdditionalModelInstalls: null);
        }

        install = await MigrateLegacyModelAsync(
                install,
                paths,
                localDataDirectory,
                plan,
                selectedGpuId,
                migrationProgress,
                cancellationToken)
            .ConfigureAwait(false);

        if (migrateLegacyGpuId)
        {
            LocalAiInstallManifest migratedManifest = install.Manifest with
            {
                SelectedGpuId = selectedGpuId,
            };
            await manifestStore.SaveAsync(migratedManifest, cancellationToken).ConfigureAwait(false);
            install = manifestStore.ResolveAndValidate(migratedManifest);
        }

        return new LocalAiReconcileResult(
            true,
            install,
            CreateRuntimeInstall(install),
            CreateModelInstall(install, localDataDirectory),
            OriginalInstall: allowIncompleteInstallation ? originalInstall : null,
            AdditionalModelInstalls: CreateAdditionalModelInstalls(install));
    }

    /// <summary>Read-only inspection for onboarding; unlike reconciliation, never migrates or saves receipts.</summary>
    public async Task<bool> InspectAsync(LocalAiResolvedInstall install, CancellationToken ct)
    {
        var model = LocalAiInstalledModel.Resolve(install.Manifest);
        var installedRuntime = LlamaRuntimeCatalog.FindInstalled(install.Manifest.RuntimeId);
        if (model is null || installedRuntime is null)
            return false;
        var runtime = await _runtimeInspector.InspectAsync(
            Path.GetDirectoryName(install.ExecutablePath)!, installedRuntime, ct).ConfigureAwait(false);
        return runtime.IsValid &&
            await _modelVerifier.VerifyActiveAsync(install, model.Weights, ct).ConfigureAwait(false);
    }

    private static LlamaRuntimeInstallResult CreateRuntimeInstall(LocalAiResolvedInstall install) =>
        new(
            Path.GetDirectoryName(install.ExecutablePath)!,
            install.ExecutablePath,
            LlamaRuntimeInstallDisposition.ReusedVerified,
            CreatedThisRun: false,
            install.Manifest.RuntimeAssets
                .Select(asset => new LocalAiVerifiedArchive(
                    asset.FileName,
                    asset.SizeBytes,
                    asset.Sha256))
                .ToArray(),
            Rollback: null);

    private static HuggingFaceModelInstallResult CreateModelInstall(
        LocalAiResolvedInstall install,
        string localDataDirectory)
    {
        if (!install.Manifest.UsesHubCache)
        {
            return new HuggingFaceModelInstallResult(
                install.ModelPath,
                CacheRoot: null,
                HuggingFaceModelInstallDisposition.ReusedVerified,
                CreatedThisRun: false,
                install.ModelPath,
                LegacyCreatedThisRun: false);
        }

        return new HuggingFaceModelInstallResult(
            install.ModelPath,
            install.Manifest.ModelCacheRoot,
            HuggingFaceModelInstallDisposition.ReusedVerified,
            CreatedThisRun: false,
            new LocalAiPaths(localDataDirectory).ResolveContainedPath(
                install.Manifest.ModelPath,
                nameof(install.Manifest.ModelPath)),
            LegacyCreatedThisRun: false);
    }

    /// <summary>
    /// Reconstructs the additional-asset install results a reused install's
    /// manifest already proves verified, so a caller that skips re-acquiring
    /// them (because <see cref="ReconcileAsync"/> just verified them) still has
    /// a populated <c>SetupContext.LocalAiAdditionalModelInstalls</c> to persist.
    /// </summary>
    private static ImmutableArray<HuggingFaceAdditionalAssetInstallResult> CreateAdditionalModelInstalls(
        LocalAiResolvedInstall install)
    {
        if (install.Manifest.AdditionalModelPaths.IsDefaultOrEmpty)
            return ImmutableArray<HuggingFaceAdditionalAssetInstallResult>.Empty;

        var builder = ImmutableArray.CreateBuilder<HuggingFaceAdditionalAssetInstallResult>(
            install.Manifest.AdditionalModelPathsOrEmpty.Length);
        foreach (string cachedAssetPath in install.Manifest.AdditionalModelPathsOrEmpty)
        {
            builder.Add(new HuggingFaceAdditionalAssetInstallResult(
                cachedAssetPath,
                install.Manifest.ModelCacheRoot!,
                HuggingFaceModelInstallDisposition.ReusedVerified,
                CreatedThisRun: false));
        }

        return builder.MoveToImmutable();
    }

    private async Task<bool> VerifyAdditionalAssetsAsync(
        LocalAiResolvedInstall install,
        LocalModelInfo model,
        CancellationToken cancellationToken)
    {
        ImmutableArray<PinnedArtifact> expected = LocalModelCatalog.AdditionalArtifacts(model);
        if (expected.IsEmpty)
            return install.Manifest.AdditionalModelAssetsOrEmpty.IsEmpty;
        if (install.Manifest.AdditionalModelPathsOrEmpty.Length != expected.Length)
            return false;

        for (int i = 0; i < expected.Length; i++)
        {
            if (!await _modelVerifier
                    .VerifyAdditionalAssetAsync(
                        install,
                        install.Manifest.AdditionalModelPathsOrEmpty[i],
                        expected[i],
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<LocalAiResolvedInstall> MigrateLegacyModelAsync(
        LocalAiResolvedInstall install,
        LocalAiPaths paths,
        string localDataDirectory,
        LocalInferencePlan plan,
        string selectedGpuId,
        IProgress<LocalAiModelMigrationProgress>? migrationProgress,
        CancellationToken cancellationToken)
    {
        if (install.Manifest.SchemaVersion != LocalAiInstallManifest.CurrentSchemaVersion)
            return install;

        string cacheRoot = _cacheRootResolver();
        if (!HuggingFaceModelInstaller.TryValidateCacheRootOwnershipBoundary(
                localDataDirectory,
                cacheRoot,
                out string cacheRootError))
        {
            throw new InvalidDataException(cacheRootError);
        }

        var migrationStore = new LocalAiManifestStore(paths, () => cacheRoot);
        LocalAiResolvedInstall migrated = await migrationStore
            .MigrateLegacyModelToHubCacheAsync(migrationProgress, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException(
                "The Local AI installation manifest disappeared during cache migration.");
        _ = ValidateRecipeMatch(migrated, plan, selectedGpuId, localDataDirectory);
        return migrated;
    }

    /// <summary>
    /// Validates the receipt against the runtime and recipe it actually recorded, and
    /// reports whether the catalog has since moved to a newer pinned runtime. A version
    /// difference is an expected upgrade, not a corrupt install, so it must not throw:
    /// throwing here ends setup with an uninstall instruction instead of upgrading.
    /// </summary>
    private static bool ValidateRecipeMatch(
        LocalAiResolvedInstall install,
        LocalInferencePlan plan,
        string selectedGpuId,
        string localDataDirectory)
    {
        LocalAiInstallManifest manifest = install.Manifest;
        LlamaRuntimeVariant installedRuntime =
            LlamaRuntimeCatalog.FindInstalled(manifest.RuntimeId) ?? plan.Runtime;
        bool runtimeUpgradePending =
            !string.Equals(installedRuntime.Id, plan.Runtime.Id, StringComparison.Ordinal);
        string expectedArchitecture = plan.Runtime.Architecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            _ => throw new InvalidDataException("The selected Local AI runtime architecture is unsupported."),
        };
        if (!string.Equals(installedRuntime.Family, plan.Model.RuntimeFamily, StringComparison.Ordinal) ||
            !string.Equals(manifest.EngineVersion, installedRuntime.ReleaseTag, StringComparison.Ordinal) ||
            !string.Equals(manifest.Architecture, expectedArchitecture, StringComparison.Ordinal) ||
            !string.Equals(manifest.RuntimeId, installedRuntime.Id, StringComparison.Ordinal) ||
            !string.Equals(manifest.ModelCatalogId, plan.Model.Id, StringComparison.Ordinal) ||
            manifest.ContextLength != plan.Profile.ContextTokens ||
            manifest.KeyCachePrecision != plan.Profile.KeyCachePrecision ||
            manifest.ValueCachePrecision != plan.Profile.ValueCachePrecision ||
            manifest.DraftKeyCachePrecision != plan.Profile.DraftKeyCachePrecision ||
            manifest.DraftValueCachePrecision != plan.Profile.DraftValueCachePrecision ||
            !GpuIdsMatch(manifest.SelectedGpuId, selectedGpuId))
        {
            throw new InvalidDataException(
                "The existing managed Local AI installation does not match the selected runtime, GPU, and model recipe.");
        }

        LocalAiComponentIdentity component = LlamaRuntimeInstaller.Component(installedRuntime);
        if (!LocalAiPathPolicy.TryResolve(
                localDataDirectory,
                component,
                out LocalAiSetupPaths setupPaths,
                out string error) ||
            !string.Equals(
                Path.GetDirectoryName(install.ExecutablePath),
                setupPaths.InstallDirectory,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                string.IsNullOrWhiteSpace(error)
                    ? "The managed llama-server path does not match the selected catalog recipe."
                    : error);
        }

        if (plan.Model.Weights.Source is not HuggingFaceRevisionSource source)
        {
            throw new InvalidDataException(
                "The managed model does not have immutable Hugging Face provenance.");
        }
        LlamaServerRouterConfiguration.ValidateArtifactReceipts(
            manifest,
            installedRuntime,
            plan.Model);

        bool modelPathMatches;
        if (manifest.UsesHubCache)
        {
            modelPathMatches =
                !string.IsNullOrWhiteSpace(manifest.ModelCacheRoot) &&
                HuggingFaceHubCache.TryGetSnapshotPaths(
                    manifest.ModelCacheRoot,
                    source.RepositoryId,
                    source.RevisionSha,
                    plan.Model.Weights.RelativePath,
                    out string expectedModelPath,
                    out _,
                    out error) &&
                string.Equals(
                    install.ModelPath,
                    expectedModelPath,
                    StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            modelPathMatches =
                LocalAiPathPolicy.TryGetModelPaths(
                    setupPaths,
                    source.RepositoryId,
                    source.RevisionSha,
                    plan.Model.Weights.RelativePath,
                    out string expectedModelPath,
                    out _,
                    out error) &&
                string.Equals(
                    install.ModelPath,
                    expectedModelPath,
                    StringComparison.OrdinalIgnoreCase);
        }

        if (!modelPathMatches)
        {
            throw new InvalidDataException(
                string.IsNullOrWhiteSpace(error)
                    ? "The managed model path does not match the selected catalog recipe."
                    : error);
        }

        return runtimeUpgradePending;
    }

    private const string LegacyGpuIdPrefix = "cuda:";

    /// <summary>The probe-format GPU ID a receipt names; older receipts prefix it with "cuda:".</summary>
    internal static string CurrentGpuId(string persistedGpuId) =>
        persistedGpuId.StartsWith(LegacyGpuIdPrefix, StringComparison.Ordinal)
            ? persistedGpuId[LegacyGpuIdPrefix.Length..]
            : persistedGpuId;

    private static bool GpuIdsMatch(string persistedGpuId, string selectedGpuId) =>
        string.Equals(persistedGpuId, selectedGpuId, StringComparison.Ordinal) ||
        string.Equals(CurrentGpuId(persistedGpuId), selectedGpuId, StringComparison.Ordinal);
}
