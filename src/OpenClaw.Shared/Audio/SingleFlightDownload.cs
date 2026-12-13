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

    /// <summary>One asset's shared task and the lifetime that belongs to it.</summary>
    internal sealed class DownloadFlight
    {
        internal DownloadFlight(SharedFlight state, Lazy<Task> work)
        {
            State = state;
            Work = work;
        }

        internal SharedFlight State { get; }
        internal Lazy<Task> Work { get; }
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
                if (await JoinExistingAsync(inFlight, key, existing, linkTransfer, waitCancellationToken).ConfigureAwait(false))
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
    {
        var state = new SharedFlight();
        var work = new Lazy<Task>(() =>
        {
            try
            {
                var token = linkTransfer ? state.Token : CancellationToken.None;
                var download = startDownload(token)
                    ?? Task.FromException(new InvalidOperationException("Download factory returned null."));
                var observe = TestOnlyCleanupHold is not null || TestOnlyAfterCleanup is not null;
                return observe ? HoldCleanupAsync(download) : download;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }, LazyThreadSafetyMode.ExecutionAndPublication);
        return new DownloadFlight(state, work);
    }

    private static async Task<bool> JoinExistingAsync(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        DownloadFlight existing,
        bool linkTransfer,
        CancellationToken callerToken)
    {
        if (!linkTransfer)
        {
            var shared = ObserveWork(inFlight, key, existing);
            await shared.WaitAsync(callerToken).ConfigureAwait(false);
            return true;
        }

        if (existing.State.IsStopping || !existing.State.TryJoin(callerToken, out var waiter))
            return await WaitForStoppingTransferAsync(existing, callerToken).ConfigureAwait(false);

        try
        {
            var task = ObserveWork(inFlight, key, existing);
            await task.WaitAsync(callerToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            waiter!.Release();
        }
    }

    /// <summary>
    /// A stopping flight is not joined. Work that has not started is left for
    /// its owner to abandon. The awaited outcome faults only after that owner
    /// removes the slot, so a retry cannot start another factory on the same entry.
    /// </summary>
    private static async Task<bool> WaitForStoppingTransferAsync(
        DownloadFlight existing,
        CancellationToken callerToken)
    {
        TestOnlyStoppingJoinObserved?.Invoke();
        if (!existing.State.IsWorkStarted)
        {
            await existing.State.Decision.WaitAsync(callerToken).ConfigureAwait(false);
            if (!existing.State.IsWorkStarted)
                return false;
        }

        return await PreviousTransferFinishedAsync(existing.State.Outcome, callerToken).ConfigureAwait(false);
    }

    private static async Task OwnFlightAsync(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        DownloadFlight flight,
        SharedFlight.Waiter? waiter,
        CancellationToken callerToken)
    {
        if (callerToken.IsCancellationRequested)
        {
            waiter?.Release();
            AbandonIfUnused(inFlight, key, flight);
            throw new OperationCanceledException(callerToken);
        }

        TestOnlyObserveEntered?.TrySetResult();
        var beforeObserve = TestOnlyBeforeObserve;
        if (beforeObserve is not null)
            await beforeObserve.ConfigureAwait(false);
        if (callerToken.IsCancellationRequested)
        {
            waiter?.Release();
            AbandonIfUnused(inFlight, key, flight);
            throw new OperationCanceledException(callerToken);
        }

        try
        {
            var task = ObserveWork(inFlight, key, flight);
            if (callerToken.CanBeCanceled)
                await task.WaitAsync(callerToken).ConfigureAwait(false);
            else
                await task.ConfigureAwait(false);
        }
        finally
        {
            waiter?.Release();
        }
    }

    private static Task ObserveWork(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        DownloadFlight flight)
    {
        var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!flight.State.TryStoreOutcome(outcome.Task))
            return flight.State.Outcome;

        Task work;
        try
        {
            work = flight.Work.Value;
        }
        catch (Exception ex)
        {
            work = Task.FromException(ex);
        }

        _ = CompleteAfterRetireAsync(inFlight, key, flight, work, outcome);
        flight.State.SignalStarted();
        return outcome.Task;
    }

    /// <summary>
    /// Removes the flight before any waiter sees a failure. A successful result
    /// is also published after removal. Waiters already holding this task still
    /// reuse that success, and a new caller cannot join the retired entry.
    /// </summary>
    private static async Task CompleteAfterRetireAsync(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        DownloadFlight flight,
        Task work,
        TaskCompletionSource outcome)
    {
        Exception? error = null;
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        inFlight.TryRemove(new KeyValuePair<string, DownloadFlight>(key, flight));
        flight.State.Dispose();
        if (error is null)
            outcome.TrySetResult();
        else
            outcome.TrySetException(error);
    }

    private static void AbandonIfUnused(
        ConcurrentDictionary<string, DownloadFlight> inFlight,
        string key,
        DownloadFlight flight)
    {
        if (!flight.State.CanAbandon())
            return;
        inFlight.TryRemove(new KeyValuePair<string, DownloadFlight>(key, flight));
        flight.State.Dispose();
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
        private int _workStarted;
        private int _cleanupClaimed;
        private int _stopping;
        private Task? _outcome;
        private readonly TaskCompletionSource _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

        public Task Decision => _decision.Task;

        public bool IsWorkStarted
        {
            get
            {
                lock (_gate)
                    return _workStarted != 0;
            }
        }

        public Task Outcome
        {
            get
            {
                lock (_gate)
                    return _outcome ?? throw new InvalidOperationException("Download flight has no outcome.");
            }
        }

        public bool TryStoreOutcome(Task outcome)
        {
            lock (_gate)
            {
                if (_cleanupClaimed != 0)
                    return false;
                _cleanupClaimed = 1;
                _workStarted = 1;
                _outcome = outcome;
                return true;
            }
        }

        public void SignalStarted() => _decision.TrySetResult();

        public bool CanAbandon()
        {
            lock (_gate)
                return _workStarted == 0 && _waiters == 0;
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

        private void Leave()
        {
            var stop = false;
            lock (_gate)
            {
                if (IsStopping)
                    return;
                _waiters--;
                if (_waiters != 0)
                    return;
                Volatile.Write(ref _stopping, 1);
                stop = true;
            }

            if (!stop)
                return;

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
                Volatile.Write(ref _stopping, 1);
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
            _decision.TrySetResult();
            _deadline?.Dispose();
            _cts.Dispose();
        }

        internal sealed class Waiter
        {
            private readonly SharedFlight _flight;
            private readonly CancellationTokenRegistration _registration;
            private int _released;

            public Waiter(SharedFlight flight, CancellationToken token)
            {
                _flight = flight;
                if (!token.CanBeCanceled)
                    return;
                _registration = token.UnsafeRegister(static state => ((Waiter)state!).Release(), this);
            }

            public void Release()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                _registration.Dispose();
                _flight.Leave();
            }
        }
    }
}
