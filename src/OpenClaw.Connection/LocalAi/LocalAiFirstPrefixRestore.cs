// One request-time lookup per managed process generation. Constructing it does no I/O.
// The caller owns forwarding (and the original body); this owner never sends an inference
// request, warms a slot, or retries. Use one instance per router, not one per conversation.
namespace OpenClaw.Connection.LocalAi;

internal enum LocalAiPrefixRestoreOutcome { Ineligible, AlreadyAttempted, Miss, Restored, Failed }

internal sealed class LocalAiFirstPrefixRestore(LocalAiPrefixSnapshotStore store)
{
    private int _attempted;
    private readonly TaskCompletionSource _prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task<LocalAiPrefixRestoreOutcome> TryRestoreAsync(LocalAiPrefixSnapshot? snapshot,
        Func<string, CancellationToken, Task<bool>> restoreFile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _attempted, 1) != 0)
        {
            // Do not let another inference warm the slot underneath a pending cold restore.
            // This barrier covers only the bounded lookup/restore, never inference or a save.
            await _prepared.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return LocalAiPrefixRestoreOutcome.AlreadyAttempted;
        }
        try
        {
            if (snapshot is null) return LocalAiPrefixRestoreOutcome.Ineligible;
            if (store.TryFind(snapshot) is null) return LocalAiPrefixRestoreOutcome.Miss;
            // The router accepts a basename relative to its launch-scoped slot-save directory.
            return await restoreFile(snapshot.FileName, cancellationToken).ConfigureAwait(false)
                ? LocalAiPrefixRestoreOutcome.Restored : LocalAiPrefixRestoreOutcome.Failed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Text.Json.JsonException or HttpRequestException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return LocalAiPrefixRestoreOutcome.Failed;
        }
        finally { _prepared.TrySetResult(); }
    }
}
