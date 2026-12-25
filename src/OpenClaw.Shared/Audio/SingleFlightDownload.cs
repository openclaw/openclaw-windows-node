using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Audio;

internal static class SingleFlightDownload
{
    /// <summary>
    /// Proofs set this to keep a stopping transfer incomplete until they
    /// release it. Production leaves it null. The wait does not cancel cleanup.
    /// AsyncLocal so one proof cannot hold another test's download.
    /// </summary>
    private static readonly AsyncLocal<Task?> CleanupHold = new();

    internal static Task? TestOnlyCleanupHold
    {
        get => CleanupHold.Value;
        set => CleanupHold.Value = value;
    }

    private static readonly AsyncLocal<TaskCompletionSource?> AfterCleanup = new();

    /// <summary>
    /// Set when the download task finishes, including its cleanup. Proofs use
    /// it to see that the install directory settled before they delete the fixture.
    /// </summary>
    internal static TaskCompletionSource? TestOnlyAfterCleanup
    {
        get => AfterCleanup.Value;
        set => AfterCleanup.Value = value;
    }

    private static readonly AsyncLocal<TimeProvider?> Clock = new();

    /// <summary>
    /// Proofs supply a manual clock so the transfer deadline starts only when
    /// the test advances it. Production leaves this unset.
    /// </summary>
    internal static TimeProvider? TestOnlyTimeProvider
    {
        get => Clock.Value;
        set => Clock.Value = value;
    }

    private static readonly AsyncLocal<Task?> BeforeStop = new();

    /// <summary>
    /// Blocks after the flight is marked stopping and before its token is
    /// canceled. Proofs use it to show a new caller does not join that flight.
    /// </summary>
    internal static Task? TestOnlyBeforeStop
    {
        get => BeforeStop.Value;
        set => BeforeStop.Value = value;
    }

    private static readonly AsyncLocal<TaskCompletionSource?> StopEntered = new();

    internal static TaskCompletionSource? TestOnlyStopEntered
    {
        get => StopEntered.Value;
        set => StopEntered.Value = value;
    }

    private static readonly AsyncLocal<Action?> StoppingJoin = new();

    internal static Action? TestOnlyStoppingJoinObserved
    {
        get => StoppingJoin.Value;
        set => StoppingJoin.Value = value;
    }

    private static readonly AsyncLocal<TaskCompletionSource?> ObserveEntered = new();

    internal static TaskCompletionSource? TestOnlyObserveEntered
    {
        get => ObserveEntered.Value;
        set => ObserveEntered.Value = value;
    }

    private static readonly AsyncLocal<Task?> BeforeObserve = new();

    /// <summary>
    /// Blocks after the flight is visible and before its work starts.
    /// Proofs use it to show a stopping retry does not run the factory.
    /// </summary>
    internal static Task? TestOnlyBeforeObserve
    {
        get => BeforeObserve.Value;
        set => BeforeObserve.Value = value;
    }

    /// <summary>One asset's shared download and the lifetime that belongs to it.</summary>
    internal sealed class DownloadFlight
    {
        private readonly Func<CancellationToken, Task> _startDownload;
        private readonly bool _linkTransfer;

        internal DownloadFlight(
            SharedFlight state,
            Func<CancellationToken, Task> startDownload,
            bool linkTransfer)
        {
            State = state;
            _startDownload = startDownload;
            _linkTransfer = linkTransfer;
        }

        internal SharedFlight State { get; }

        /// <summary>
        /// Only the publisher invokes the factory. Joiners wait on the published outcome.
        /// </summary>
        internal Task InvokeFactory()
        {
            try
            {
                var token = _linkTransfer ? State.Token : CancellationToken.None;
                var download = _startDownload(token)
                    ?? Task.FromException(new InvalidOperationException("Download factory returned null."));
                var observe = TestOnlyCleanupHold is not null || TestOnlyAfterCleanup is not null;
                return observe ? HoldCleanupAsync(download) : download;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }
    }

    public static async Task RunAsync(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        Func<CancellationToken, Task> startDownload,
        CancellationToken waitCancellationToken = default,
        TimeSpan? operationTimeout = null)
    {
        // Whisper and Piper pass a deadline so the last waiter can stop the
        // transfer. Kokoro omits it and only stops that caller's wait.
        var linkTransfer = operationTimeout is { } timeout && timeout > TimeSpan.Zero;

        while (true)
        {
            ThrowIfCallerCanceled(waitCancellationToken);
            if (inFlight.TryGetValue(key, out var existing))
            {
                if (await JoinExistingAsync(existing, linkTransfer, waitCancellationToken).ConfigureAwait(false))
                    return;
                continue;
            }

            ThrowIfCallerCanceled(waitCancellationToken);
            var created = CreateFlight(linkTransfer, startDownload);
            // Count this caller before the entry is visible. Otherwise another
            // caller can join, cancel, and stop the flight before this caller
            // is admitted, and this caller then sees a cancellation it did not request.
            SharedFlight.Waiter? publisher = null;
            if (linkTransfer)
            {
                if (!created.State.TryJoin(waitCancellationToken, out publisher))
                {
                    created.State.Dispose();
                    throw new OperationCanceledException(waitCancellationToken);
                }

                if (waitCancellationToken.IsCancellationRequested)
                {
                    publisher?.Release();
                    created.State.Dispose();
                    throw new OperationCanceledException(waitCancellationToken);
                }
            }

            if (!inFlight.TryAdd(key, created))
            {
                publisher?.Release();
                created.State.Dispose();
                continue;
            }

            created.State.StartDeadline(linkTransfer ? operationTimeout : null);
            await OwnFlightAsync(inFlight, key, created, publisher, waitCancellationToken).ConfigureAwait(false);
            return;
        }
    }

    private static void ThrowIfCallerCanceled(CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested)
            throw new OperationCanceledException(callerToken);
    }

    private static DownloadFlight CreateFlight(
        bool linkTransfer,
        Func<CancellationToken, Task> startDownload)
        => new(new SharedFlight(), startDownload, linkTransfer);

    private static async Task<bool> JoinExistingAsync(
        DownloadFlight existing,
        bool linkTransfer,
        CancellationToken callerToken)
    {
        if (!linkTransfer)
        {
            await existing.State.Outcome.WaitAsync(callerToken).ConfigureAwait(false);
            return true;
        }

        if (!existing.State.TryJoin(callerToken, out var waiter))
        {
            TestOnlyStoppingJoinObserved?.Invoke();
            return await PreviousTransferFinishedAsync(existing.State.Outcome, callerToken).ConfigureAwait(false);
        }

        try
        {
            await existing.State.Outcome.WaitAsync(callerToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            waiter!.Release();
        }
    }

    private static async Task OwnFlightAsync(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        DownloadFlight flight,
        SharedFlight.Waiter? waiter,
        CancellationToken callerToken)
    {
        TestOnlyObserveEntered?.TrySetResult();
        var beforeObserve = TestOnlyBeforeObserve;
        if (beforeObserve is not null)
            await beforeObserve.ConfigureAwait(false);
        if (callerToken.IsCancellationRequested)
            waiter?.Release();

        // Even a canceled publisher owes admitted waiters (and wait-only
        // Kokoro) a transfer. A stopped flight instead retires without I/O.
        _ = CompleteAfterRetireAsync(inFlight, key, flight);
        try
        {
            ThrowIfCallerCanceled(callerToken);
            await flight.State.Outcome.WaitAsync(callerToken).ConfigureAwait(false);
        }
        finally
        {
            waiter?.Release();
        }
    }

    /// <summary>
    /// Removes the flight before any waiter sees a failure. A successful result
    /// is also published after removal. Waiters already holding this task still
    /// reuse that success, and a new caller cannot join the retired entry.
    /// </summary>
    private static async Task CompleteAfterRetireAsync(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        DownloadFlight flight)
    {
        Exception? error = null;
        try
        {
            if (flight.State.IsStopping)
                throw new OperationCanceledException(flight.State.Token);
            await flight.InvokeFactory().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        inFlight.TryRemove(new KeyValuePair<string, DownloadFlight>(key, flight));
        flight.State.Dispose();
        flight.State.Complete(error);
    }

    /// <summary>
    /// Waits until the previous transfer finishes. The caller token stops only
    /// this wait. A successful transfer is reused. A canceled or failed transfer
    /// lets this caller start again. Canceling this caller does not start a
    /// replacement and does not cancel the transfer that is still cleaning up.
    /// </summary>
    /// <returns>True when that transfer completed and the caller should return.</returns>
    private static async Task<bool> PreviousTransferFinishedAsync(Task previous, CancellationToken callerToken)
    {
        try
        {
            await previous.WaitAsync(callerToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (callerToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(callerToken);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task HoldCleanupAsync(Task work)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        finally
        {
            TestOnlyAfterCleanup?.TrySetResult();
            var hold = TestOnlyCleanupHold;
            if (hold is not null)
                await hold.ConfigureAwait(false);
        }
    }

    internal sealed class SharedFlight : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cts = new();
        private ITimer? _deadline;
        private int _waiters;
        private int _stopping;
        private const int LastWaiterLeft = 1;
        private const int DeadlineExpired = 2;
        private readonly TaskCompletionSource _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Token => _cts.Token;
        public bool IsStopping => Volatile.Read(ref _stopping) != 0;

        public void StartDeadline(TimeSpan? operationTimeout)
        {
            if (_deadline is not null || operationTimeout is not { } timeout || timeout <= TimeSpan.Zero)
                return;
            var clock = TestOnlyTimeProvider ?? TimeProvider.System;
            _deadline = clock.CreateTimer(
                static state => ((SharedFlight)state!).BeginStop(),
                this,
                timeout,
                Timeout.InfiniteTimeSpan);
        }

        public Task Outcome => _outcome.Task;

        public void Complete(Exception? error)
        {
            if (error is null)
                _outcome.SetResult();
            else if (error is OperationCanceledException canceled &&
                     Volatile.Read(ref _stopping) != DeadlineExpired &&
                     (_deadline is null || canceled.InnerException is not TimeoutException))
                _outcome.SetCanceled(canceled.CancellationToken);
            else
            {
                _outcome.SetException(error is OperationCanceledException
                    ? new TimeoutException("The shared voice download timed out.", error)
                    : error);
                // All waiters may have left during cleanup.
                _ = Outcome.Exception;
            }
        }

        /// <summary>
        /// Admits one waiter, or refuses when this flight is already stopping.
        /// The stopping flag and the zero-waiter transition share one lock.
        /// </summary>
        public bool TryJoin(CancellationToken callerToken, out Waiter? waiter)
        {
            waiter = null;
            lock (_gate)
            {
                if (IsStopping)
                    return false;

                _waiters++;
            }

            waiter = new Waiter(this, callerToken);
            return true;
        }

        private void Leave(ref bool released)
        {
            lock (_gate)
            {
                if (released)
                    return;
                released = true;
                _waiters--;
                if (_waiters != 0 || IsStopping)
                    return;
                Volatile.Write(ref _stopping, LastWaiterLeft);
            }

            TestOnlyStopEntered?.TrySetResult();
            TestOnlyBeforeStop?.GetAwaiter().GetResult();
            CancelFlight();
        }

        public void BeginStop()
        {
            lock (_gate)
            {
                if (IsStopping)
                    return;
                Volatile.Write(ref _stopping, DeadlineExpired);
            }

            CancelFlight();
        }

        private void CancelFlight()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _deadline?.Dispose();
            _cts.Dispose();
        }

        internal sealed class Waiter
        {
            private readonly SharedFlight _flight;
            private readonly CancellationTokenRegistration _registration;
            private bool _released;

            public Waiter(SharedFlight flight, CancellationToken token)
            {
                _flight = flight;
                if (!token.CanBeCanceled)
                    return;
                _registration = token.UnsafeRegister(static state => ((Waiter)state!).Release(), this);
            }

            public void Release()
            {
                _flight.Leave(ref _released);
                _registration.Unregister();
            }
        }
    }
}
