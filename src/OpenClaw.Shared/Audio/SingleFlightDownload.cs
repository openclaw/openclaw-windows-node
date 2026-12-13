using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Audio;

internal static class SingleFlightDownload
{
    private static readonly ConditionalWeakTable<Lazy<Task>, SharedFlight> Flights = new();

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

    public static async Task RunAsync(
        ConcurrentDictionary<string, Lazy<Task>> inFlight,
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
            var flight = new SharedFlight(linkTransfer ? operationTimeout : null);
            var candidate = new Lazy<Task>(() =>
            {
                try
                {
                    var token = linkTransfer ? flight.Token : CancellationToken.None;
                    var work = startDownload(token)
                        ?? Task.FromException(new InvalidOperationException("Download factory returned null."));
                    var observe = TestOnlyCleanupHold is not null || TestOnlyAfterCleanup is not null;
                    return observe ? HoldCleanupAsync(work) : work;
                }
                catch (Exception ex)
                {
                    return Task.FromException(ex);
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication);

            Flights.Add(candidate, flight);
            var lazy = inFlight.GetOrAdd(key, candidate);
            var ownsFlight = ReferenceEquals(lazy, candidate);
            if (!ownsFlight)
            {
                Flights.Remove(candidate);
                flight.Dispose();
            }

            Flights.TryGetValue(lazy, out var active);
            if (!ownsFlight && active is null)
            {
                if (await PreviousTransferFinishedAsync(lazy.Value, waitCancellationToken).ConfigureAwait(false))
                    return;
                continue;
            }

            CancellationTokenRegistration registration = default;
            if (linkTransfer && active is not null && !active.TryJoin(waitCancellationToken, out registration))
            {
                if (await PreviousTransferFinishedAsync(lazy.Value, waitCancellationToken).ConfigureAwait(false))
                    return;
                continue;
            }

            Task task;
            try
            {
                task = lazy.Value;
            }
            catch
            {
                registration.Dispose();
                inFlight.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, lazy));
                throw;
            }

            _ = task.ContinueWith(
                _ =>
                {
                    registration.Dispose();
                    inFlight.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, lazy));
                    if (ownsFlight && active is not null)
                    {
                        Flights.Remove(lazy);
                        active.Dispose();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            if (waitCancellationToken.CanBeCanceled)
                await task.WaitAsync(waitCancellationToken).ConfigureAwait(false);
            else
                await task.ConfigureAwait(false);
            return;
        }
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

    private sealed class SharedFlight : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly ITimer? _deadline;
        private int _waiters;
        private int _stopping;
        public CancellationToken Token => _cts.Token;
        public bool IsStopping => Volatile.Read(ref _stopping) != 0;

        public SharedFlight(TimeSpan? operationTimeout)
        {
            if (operationTimeout is { } timeout && timeout > TimeSpan.Zero)
            {
                var clock = TestOnlyTimeProvider ?? TimeProvider.System;
                _deadline = clock.CreateTimer(
                    static state => ((SharedFlight)state!).BeginStop(),
                    this,
                    timeout,
                    Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        /// Admits one waiter, or refuses when this flight is already stopping.
        /// The stopping flag and the zero-waiter transition share one lock.
        /// </summary>
        public bool TryJoin(CancellationToken callerToken, out CancellationTokenRegistration registration)
        {
            registration = default;
            lock (_gate)
            {
                if (IsStopping)
                {
                    TestOnlyStoppingJoinObserved?.Invoke();
                    return false;
                }

                _waiters++;
            }

            if (callerToken.CanBeCanceled)
            {
                registration = callerToken.UnsafeRegister(
                    static state => ((SharedFlight)state!).Leave(),
                    this);
            }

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
            _deadline?.Dispose();
            _cts.Dispose();
        }
    }
}
