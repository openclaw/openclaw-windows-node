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

        public bool PartialExistedBeforeInstall { get; init; }

        public void ReleaseAfterFailedPublish()
        {
            Partial?.Commit();
            Partial?.Dispose();
            Partial = null;
            Staged?.Dispose();
            Staged = null;
        }

        public void CommitPartialDiscardStage()
        {
            Partial?.Commit();
            Staged?.Dispose();
            Staged = null;
        }

        public void RollbackRejectedPublication()
        {
            if (PartialExistedBeforeInstall)
                Partial?.Commit();
            Partial?.Dispose();
            Partial = null;
            Staged?.Dispose();
            Staged = null;
        }

        public void Dispose()
        {
            Staged?.Dispose();
            Partial?.Dispose();
            Directory.Dispose();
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
            LocalAiManifestMigration.CacheMigrationFile? partial = directory.TryOpenExisting(partialFileName);
            transaction = new ModelCacheTransaction
            {
                Directory = directory,
                Partial = partial,
                PartialExistedBeforeInstall = partial is not null,
            };
            return await body(transaction).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            transaction?.CommitPartialDiscardStage();
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or HttpRequestException or TransientHuggingFaceModelInstallException)
        {
            transaction?.ReleaseAfterFailedPublish();
            throw;
        }
        catch (HuggingFaceModelInstallException) when (transaction?.PartialExistedBeforeInstall == true)
        {
            // A later run can truncate and retry a non-resumable complete partial.
            transaction?.CommitPartialDiscardStage();
            throw;
        }
        catch (InvalidDataException)
        {
            transaction?.RollbackRejectedPublication();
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
                transaction.ReleaseAfterFailedPublish();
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

        if (transaction.PartialExistedBeforeInstall && transaction.Staged is null)
            activePartial.Commit();
        TestOnlyBeforePublicationCheck?.Invoke();
        transaction.Directory.RequirePromotedFile(activePartial.Stream.SafeFileHandle, destinationFileName);
        activePartial.Commit();
        if (transaction.Staged is not null)
        {
            transaction.Partial!.Dispose();
            transaction.Partial = transaction.Staged;
            transaction.Staged = null;
        }

        return CachePublication.Published;
    }
}
