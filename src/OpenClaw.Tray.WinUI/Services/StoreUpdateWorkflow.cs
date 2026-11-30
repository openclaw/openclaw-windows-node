// Runs one manual Store update without retrying an unconfirmed deployment.
// Usage: await workflow.RunAsync(storeRelease, createBackend, publish, deadline.Token).
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Services;

internal enum StoreUpdateState
{
    Checking, Installing, Current, Completed, Canceled, Failed, Unknown, Unsupported, Busy
}

/// <summary>Native Store boundary. An instance retains the packages returned by its check.</summary>
internal interface IStoreUpdateBackend
{
    Task<bool> CheckAsync();
    Task<StoreUpdateState> InstallAsync();
}

/// <summary>Owns single-flight admission and the observation deadline, not Windows deployment.</summary>
internal sealed class StoreUpdateWorkflow(Action<Exception> reportError)
{
    private Task<StoreUpdateState>? _operation;

    public bool IsRunning => _operation is { IsCompleted: false };

    /// <summary>
    /// Checks and requests an update only for an admitted Store release. Expiry stops
    /// observation, not deployment; a still-running native operation blocks another request.
    /// Call on the UI thread.
    /// </summary>
    public async Task<StoreUpdateState> RunAsync(
        bool storeRelease,
        Func<IStoreUpdateBackend> createBackend,
        Action<StoreUpdateState> publish,
        CancellationToken deadline)
    {
        if (!storeRelease)
            return StoreUpdateState.Unsupported;
        if (IsRunning)
            return StoreUpdateState.Busy;
        if (deadline.IsCancellationRequested)
            return StoreUpdateState.Unknown;

        _operation = ExecuteAsync(createBackend, publish, deadline);
        try
        {
            return await _operation.WaitAsync(deadline);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return StoreUpdateState.Unknown;
        }
    }

    private async Task<StoreUpdateState> ExecuteAsync(
        Func<IStoreUpdateBackend> createBackend,
        Action<StoreUpdateState> publish,
        CancellationToken deadline)
    {
        var installRequested = false;
        try
        {
            publish(StoreUpdateState.Checking);
            var backend = createBackend();
            var available = await backend.CheckAsync();
            // A late check must never start an installation after the caller stopped waiting.
            deadline.ThrowIfCancellationRequested();
            if (!available)
                return StoreUpdateState.Current;

            publish(StoreUpdateState.Installing);
            deadline.ThrowIfCancellationRequested();
            installRequested = true;
            return await backend.InstallAsync();
        }
        catch (OperationCanceledException)
        {
            return StoreUpdateState.Unknown;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException
            or UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            reportError(error);
            return installRequested ? StoreUpdateState.Unknown : StoreUpdateState.Failed;
        }
    }
}
