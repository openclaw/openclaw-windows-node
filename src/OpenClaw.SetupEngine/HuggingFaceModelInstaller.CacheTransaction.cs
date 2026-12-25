// One cache transaction for the primary model and an additional asset.
// Publication, a failed rename, and rollback live here. The primary caller
// still writes the legacy compatibility copy.

using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.SetupEngine;

internal sealed partial class HuggingFaceModelInstaller
{
    private enum CachePublication
    {
        Published,
        ReusedWinner,
    }

    /// <summary>
    /// Owns the saved partial, the unpublished stage, and the cache directory
    /// for one acquisition. Rollback methods leave the directory open so the
    /// caller can finish the original exception.
    /// </summary>
    private sealed class ModelCacheTransaction : IDisposable
    {
        public required LocalAiManifestMigration.SafeCacheDirectory Directory { get; init; }

        public LocalAiManifestMigration.CacheMigrationFile? Partial { get; set; }

        public LocalAiManifestMigration.CacheMigrationFile? Staged { get; set; }

        public bool PartialExistedBeforeInstall { get; set; }

        // A retry may protect bytes written by an earlier request in this same install.
        public bool StagingReplacement { get; set; }

        public void ReleaseAfterFailure(Exception failure)
        {
            if (PartialExistedBeforeInstall || StagingReplacement ||
                failure is OperationCanceledException or IOException or HttpRequestException or TransientHuggingFaceModelInstallException)
                Partial?.Commit();

            if (Staged is not null)
            {
                if (TryDiscardStage(Staged) is { } cleanup)
                    failure.Data["StageCleanup"] = cleanup.ToString();
                Staged = null;
            }

            try
            {
                Partial?.Dispose();
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                failure.Data["PartialCleanup"] = cleanup.ToString();
            }
            Partial = null;
        }

        public void Dispose()
        {
            using (Directory)
            using (Partial)
                Staged?.Dispose();
        }
    }

    private async Task<T> RunModelCacheTransactionAsync<T>(
        string cacheRoot,
        string destinationDirectory,
        string partialFileName,
        Func<ModelCacheTransaction, Task<T>> body)
    {
        ModelCacheTransaction? transaction = null;
        try
        {
            LocalAiManifestMigration.SafeCacheDirectory directory =
                LocalAiManifestMigration.SafeCacheDirectory.OpenOrCreate(cacheRoot, destinationDirectory);
            transaction = new ModelCacheTransaction { Directory = directory };
            transaction.Partial = directory.TryOpenExisting(partialFileName);
            transaction.PartialExistedBeforeInstall = transaction.Partial is not null;
            return await body(transaction).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            transaction?.ReleaseAfterFailure(failure);
            throw;
        }
        finally
        {
            transaction?.Dispose();
        }
    }

    private async Task<CachePublication> PublishVerifiedCacheFileAsync(
        ModelCacheTransaction transaction,
        LocalAiManifestMigration.CacheMigrationFile activePartial,
        string destinationFileName,
        string cacheRoot,
        string modelPath,
        long sizeBytes,
        Sha256Digest sha256,
        Func<FileStream, Task>? onReusedWinner,
        IProgress<HuggingFaceModelInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            activePartial.Promote(destinationFileName);
        }
        catch (IOException ex)
        {
            if (transaction.Staged is not null)
                transaction.ReleaseAfterFailure(ex);
            else
            {
                if (transaction.PartialExistedBeforeInstall)
                    activePartial.Commit();
                activePartial.Dispose();
                transaction.Partial = null;
            }

            await using FileStream? winner =
                await HuggingFaceHubCache.TryOpenVerifiedCacheFileAsync(
                        cacheRoot,
                        modelPath,
                        sizeBytes,
                        sha256,
                        new VerificationProgress(this, progress, sizeBytes),
                        cancellationToken)
                    .ConfigureAwait(false);
            if (winner is null)
            {
                throw new HuggingFaceModelInstallException(
                    "The Hugging Face cache destination changed before promotion.",
                    ex);
            }

            if (onReusedWinner is not null)
                await onReusedWinner(winner).ConfigureAwait(false);
            return CachePublication.ReusedWinner;
        }

        // After rename a new file is no longer a resumable partial. Even an I/O
        // failure checking its identity must roll it back as an unpublished stage.
        if (!transaction.PartialExistedBeforeInstall && transaction.Staged is null)
        {
            transaction.Staged = activePartial;
            transaction.Partial = null;
        }
        TestOnlyBeforePublicationCheck?.Invoke();
        transaction.Directory.RequirePromotedFile(activePartial.Stream.SafeFileHandle, destinationFileName);
        activePartial.Commit();
        if (transaction.Staged is not null)
        {
            transaction.Partial?.Dispose();
            transaction.Partial = transaction.Staged;
            transaction.Staged = null;
        }

        return CachePublication.Published;
    }
}
