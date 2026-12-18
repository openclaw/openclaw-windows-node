// Runs one manual Store update without retrying an unconfirmed deployment.
// Usage: await workflow.RunAsync(storeRelease, createBackend, publish, deadline.Token).
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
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
    bool IsOwnerAvailable { get; }
    Task<bool> CheckAsync();
    void PrepareInstall();
    Task<StoreUpdateState> InstallAsync();
}

/// <summary>Owns single-flight admission and the observation deadline, not Windows deployment.</summary>
internal sealed class StoreUpdateWorkflow(Action<Exception> reportError)
{
    private Task<StoreUpdateState>? _operation;

    public bool IsRunning => _operation is { IsCompleted: false };

    // CsWinRT projects some HRESULTs into managed exceptions instead of COMException.
    internal static bool IsBoundaryFailure(Exception error) =>
        error is COMException or InvalidOperationException or UnauthorizedAccessException
            or IOException or ArgumentException or NotSupportedException or TimeoutException
            or NotImplementedException or InvalidCastException or NullReferenceException
            or ArithmeticException or BadImageFormatException or JsonException
            or CryptographicException or WaitHandleCannotBeOpenedException;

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

            if (!backend.IsOwnerAvailable)
                throw new InvalidOperationException("The Store update owner window closed.");
            backend.PrepareInstall();
            // Preparation can block on persistence. Recheck both admission conditions
            // after it and after presentation callbacks, immediately before dispatch.
            publish(StoreUpdateState.Installing);
            deadline.ThrowIfCancellationRequested();
            if (!backend.IsOwnerAvailable)
                throw new InvalidOperationException("The Store update owner window closed.");
            installRequested = true;
            return await backend.InstallAsync();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return StoreUpdateState.Unknown;
        }
        catch (OperationCanceledException error)
        {
            reportError(error);
            return installRequested ? StoreUpdateState.Unknown : StoreUpdateState.Canceled;
        }
        catch (Exception error) when (IsBoundaryFailure(error))
        {
            reportError(error);
            return installRequested ? StoreUpdateState.Unknown : StoreUpdateState.Failed;
        }
    }
}
