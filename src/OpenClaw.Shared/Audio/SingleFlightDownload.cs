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
                    return TestOnlyCleanupHold is null ? work : HoldCleanupAsync(work);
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
            if (!ownsFlight && (active is null || active.IsStopping))
            {
                if (await PreviousTransferFinishedAsync(lazy.Value, waitCancellationToken).ConfigureAwait(false))
                    return;
                continue;
            }

            CancellationTokenRegistration registration = default;
            if (linkTransfer && active is not null)
            {
                Interlocked.Increment(ref active.Waiters);
                if (active.IsStopping)
                {
                    Interlocked.Decrement(ref active.Waiters);
                    if (await PreviousTransferFinishedAsync(lazy.Value, waitCancellationToken).ConfigureAwait(false))
                        return;
                    continue;
                }

                if (waitCancellationToken.CanBeCanceled)
                {
                    registration = waitCancellationToken.UnsafeRegister(static state =>
                    {
                        var shared = (SharedFlight)state!;
                        if (Interlocked.Decrement(ref shared.Waiters) == 0)
                            shared.BeginStop();
                    }, active);
                }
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
    /// this wait. A canceled caller does not start a replacement and does not
    /// cancel the transfer that is still cleaning up.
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
        catch (OperationCanceledException)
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
            var hold = TestOnlyCleanupHold;
            if (hold is not null)
                await hold.ConfigureAwait(false);
        }
    }

    private sealed class SharedFlight : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Timer? _timer;
        private int _stopping;
        public int Waiters;
        public CancellationToken Token => _cts.Token;
        public bool IsStopping => Volatile.Read(ref _stopping) != 0;

        public SharedFlight(TimeSpan? operationTimeout)
        {
            if (operationTimeout is { } timeout && timeout > TimeSpan.Zero)
                _timer = new Timer(_ => BeginStop(), null, timeout, Timeout.InfiniteTimeSpan);
        }

        public void BeginStop()
        {
            Volatile.Write(ref _stopping, 1);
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
            _timer?.Dispose();
            _cts.Dispose();
        }
    }
}
