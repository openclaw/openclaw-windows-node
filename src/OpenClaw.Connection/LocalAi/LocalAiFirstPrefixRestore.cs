// One request-time lookup per managed process generation. Constructing it does no I/O.
// The caller owns forwarding (and the original body); this owner never sends an inference
// request, warms a slot, or retries. Use one instance per router, not one per conversation.
namespace OpenClaw.Connection.LocalAi;

internal enum LocalAiPrefixRestoreOutcome { Ineligible, AlreadyAttempted, Miss, Restored, Failed }

internal sealed class LocalAiFirstPrefixRestore(LocalAiPrefixSnapshotStore store, Action retireGeneration)
{
    private int _attempted;
    private readonly TaskCompletionSource<bool> _prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task<LocalAiPrefixRestoreOutcome> TryRestoreAsync(LocalAiPrefixSnapshot? snapshot,
        Func<string, CancellationToken, Task<bool>> restoreFile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _attempted, 1) != 0)
        {
            // Do not let another inference warm the slot underneath a pending cold restore.
            // This barrier covers only the bounded lookup/restore, never inference or a save.
            if (!await _prepared.Task.WaitAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The slot restore was not confirmed. Do not reuse this router generation.");
            return LocalAiPrefixRestoreOutcome.AlreadyAttempted;
        }
        bool restorePending = false;
        try
        {
            if (snapshot is null) return LocalAiPrefixRestoreOutcome.Ineligible;
            if (store.TryFind(snapshot) is null) return LocalAiPrefixRestoreOutcome.Miss;
            cancellationToken.ThrowIfCancellationRequested();
            // Losing the reply does not stop the router. Only a completed attempt can
            // release this generation for inference, including an explicit refusal.
            restorePending = true;
            bool restored = await restoreFile(snapshot.FileName, cancellationToken).ConfigureAwait(false);
            restorePending = false;
            return restored ? LocalAiPrefixRestoreOutcome.Restored : LocalAiPrefixRestoreOutcome.Failed;
        }
        catch (Exception ex) when (!restorePending && ex is (IOException or UnauthorizedAccessException or InvalidDataException))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return LocalAiPrefixRestoreOutcome.Failed;
        }
        finally
        {
            _prepared.TrySetResult(!restorePending);
            if (restorePending) retireGeneration();
        }
    }
}
