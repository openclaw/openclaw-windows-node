using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Audio;
using OpenClaw.TestSupport;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SingleFlightDownloadTests
{
    // Hang guard for one event-driven step. It only absorbs scheduling delay.
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_VOICE_DOWNLOAD_STEP_TIMEOUT_SECONDS"), out var stepSeconds) && stepSeconds > 0
            ? TimeSpan.FromSeconds(stepSeconds)
            : TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ConcurrentCallers_StartOnlyOneSharedOperation()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        Task Start(CancellationToken _)
        {
            Interlocked.Increment(ref started);
            return release.Task;
        }

        var callers = new Task[50];
        for (var i = 0; i < callers.Length; i++)
        {
            callers[i] = SingleFlightDownload.RunAsync(inFlight, "asset", Start);
        }

        await WaitUntilAsync(() => Volatile.Read(ref started) == 1);
        release.SetResult();
        await Task.WhenAll(callers);

        Assert.Equal(1, Volatile.Read(ref started));
        await WaitUntilAsync(() => inFlight.IsEmpty);
    }

    [Fact]
    public async Task CancelingOneWaiter_DoesNotCancelSharedOperation()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        CancellationToken sharedToken = default;

        Task Start(CancellationToken token)
        {
            sharedToken = token;
            Interlocked.Increment(ref started);
            return release.Task;
        }

        using var callerCts = new CancellationTokenSource();
        var canceledWaiter = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, callerCts.Token, TimeSpan.FromMinutes(30));
        await WaitUntilAsync(() => Volatile.Read(ref started) == 1);

        var continuingWaiter = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, default, TimeSpan.FromMinutes(30));
        callerCts.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() => canceledWaiter);
        Assert.True(sharedToken.CanBeCanceled);
        Assert.False(sharedToken.IsCancellationRequested);

        release.SetResult();
        await continuingWaiter;

        Assert.Equal(1, Volatile.Read(ref started));
        await WaitUntilAsync(() => inFlight.IsEmpty);
    }

    [Fact]
    public async Task CancelingTheOnlyWaiter_CancelsTheSharedOperation()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sharedToken = default;

        Task Start(CancellationToken token)
        {
            sharedToken = token;
            started.TrySetResult();
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        }

        using var callerCts = new CancellationTokenSource();
        var waiter = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, callerCts.Token, TimeSpan.FromMinutes(30));
        await started.Task;
        callerCts.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() => waiter);
        await WaitUntilAsync(() => sharedToken.IsCancellationRequested);
    }

    [Fact]
    public async Task CancelingTheOnlyWaiter_WithoutTransferTimeout_LeavesTheTransferRunning()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sharedToken = default;

        Task Start(CancellationToken token)
        {
            sharedToken = token;
            started.TrySetResult();
            return release.Task;
        }

        using var callerCts = new CancellationTokenSource();
        var waiter = SingleFlightDownload.RunAsync(inFlight, "asset", Start, callerCts.Token);
        await started.Task;
        callerCts.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() => waiter);
        Assert.False(sharedToken.CanBeCanceled);
        release.SetResult();
        await WaitUntilAsync(() => inFlight.IsEmpty);
    }

    [Fact]
    public async Task RetryAfterTheTransferStops_StartsAFreshDownload()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        CancellationToken? secondToken = null;

        Task Start(CancellationToken token)
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.TrySetResult();
                return firstRelease.Task.WaitAsync(token);
            }

            secondToken = token;
            return Task.CompletedTask;
        }

        using var callerCts = new CancellationTokenSource();
        var first = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, callerCts.Token, TimeSpan.FromMinutes(30));
        await started.Task;
        callerCts.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => first);

        var retry = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, default, TimeSpan.FromMinutes(30));
        firstRelease.TrySetResult();
        await retry;

        Assert.Equal(2, Volatile.Read(ref attempts));
        Assert.True(secondToken?.CanBeCanceled);
        Assert.False(secondToken!.Value.IsCancellationRequested);
    }

    [Fact]
    public async Task CancelingARetryDuringCleanup_DoesNotStartAnotherDownload()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var firstHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;

        Task Start(CancellationToken token)
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.TrySetResult();
                return firstHold.Task;
            }

            return Task.CompletedTask;
        }

        using var firstCaller = new CancellationTokenSource();
        var first = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, firstCaller.Token, TimeSpan.FromMinutes(30));
        await started.Task;
        firstCaller.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => first);

        using var retryCaller = new CancellationTokenSource();
        var retry = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, retryCaller.Token, TimeSpan.FromMinutes(30));
        retryCaller.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() => retry.WaitAsync(StepTimeout));
        Assert.False(firstHold.Task.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref attempts));

        firstHold.TrySetCanceled();
        await WaitUntilAsync(() => inFlight.IsEmpty);
        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task JoiningWhileTheLastWaiterStops_DoesNotInheritThatCancellation()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var firstHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawStoppingJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        SingleFlightDownload.TestOnlyBeforeStop = releaseStop.Task;
        SingleFlightDownload.TestOnlyStopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyStoppingJoinObserved = () => sawStoppingJoin.TrySetResult();

        Task Start(CancellationToken token)
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1)
            {
                started.TrySetResult();
                return firstHold.Task.WaitAsync(token);
            }

            secondStarted.TrySetResult();
            return secondHold.Task;
        }

        try
        {
            using var firstCaller = new CancellationTokenSource();
            var first = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, firstCaller.Token, TimeSpan.FromMinutes(30));
            await started.Task.WaitAsync(StepTimeout);
            var cancel = Task.Run(firstCaller.Cancel);
            await SingleFlightDownload.TestOnlyStopEntered!.Task.WaitAsync(StepTimeout);

            using var secondCaller = new CancellationTokenSource();
            var second = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, secondCaller.Token, TimeSpan.FromMinutes(30));
            await sawStoppingJoin.Task.WaitAsync(StepTimeout);
            releaseStop.TrySetResult();
            await cancel.WaitAsync(StepTimeout);
            await secondStarted.Task.WaitAsync(StepTimeout);

            Assert.False(secondCaller.IsCancellationRequested);
            Assert.False(second.IsCompleted);
            Assert.Equal(2, Volatile.Read(ref attempts));
            firstHold.TrySetCanceled();
            secondHold.TrySetResult();
            await second.WaitAsync(StepTimeout);
            await WaitUntilAsync(() => inFlight.IsEmpty);
        }
        finally
        {
            releaseStop.TrySetResult();
            firstHold.TrySetCanceled();
            secondHold.TrySetResult();
            SingleFlightDownload.TestOnlyBeforeStop = null;
            SingleFlightDownload.TestOnlyStopEntered = null;
            SingleFlightDownload.TestOnlyStoppingJoinObserved = null;
        }
    }

    [Fact]
    public async Task RetryAfterAStoppedFlightSucceeds_DoesNotStartAnotherDownload()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var firstResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawStoppingJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        SingleFlightDownload.TestOnlyStoppingJoinObserved = () => sawStoppingJoin.TrySetResult();

        Task Start(CancellationToken _)
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.TrySetResult();
                return firstResult.Task;
            }

            return Task.CompletedTask;
        }

        try
        {
            using var firstCaller = new CancellationTokenSource();
            var first = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, firstCaller.Token, TimeSpan.FromMinutes(30));
            await started.Task.WaitAsync(StepTimeout);
            firstCaller.Cancel();
            await Assert.ThrowsAsync<TaskCanceledException>(() => first);

            var second = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, CancellationToken.None, TimeSpan.FromMinutes(30));
            await sawStoppingJoin.Task.WaitAsync(StepTimeout);
            firstResult.TrySetResult();
            await second.WaitAsync(StepTimeout);
            Assert.Equal(1, Volatile.Read(ref attempts));
        }
        finally
        {
            firstResult.TrySetResult();
            SingleFlightDownload.TestOnlyStoppingJoinObserved = null;
        }
    }

    [Fact]
    public async Task RetryAfterAStoppedFlightFails_StartsAFreshDownload()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var firstResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawStoppingJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var secondRanOnTheOriginalFlight = false;
        SingleFlightDownload.DownloadFlight? original = null;
        SingleFlightDownload.TestOnlyStoppingJoinObserved = () => sawStoppingJoin.TrySetResult();

        Task Start(CancellationToken _)
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1)
            {
                inFlight.TryGetValue("asset", out original);
                started.TrySetResult();
                return firstResult.Task;
            }

            secondRanOnTheOriginalFlight = original is not null
                && inFlight.TryGetValue("asset", out var current)
                && ReferenceEquals(current, original);
            return Task.CompletedTask;
        }

        try
        {
            using var firstCaller = new CancellationTokenSource();
            var first = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, firstCaller.Token, TimeSpan.FromMinutes(30));
            await started.Task.WaitAsync(StepTimeout);
            firstCaller.Cancel();
            await Assert.ThrowsAsync<TaskCanceledException>(() => first);

            var second = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, CancellationToken.None, TimeSpan.FromMinutes(30));
            await sawStoppingJoin.Task.WaitAsync(StepTimeout);
            firstResult.TrySetException(new InvalidOperationException("layout"));
            await second.WaitAsync(StepTimeout);
            Assert.Equal(2, Volatile.Read(ref attempts));
            Assert.False(secondRanOnTheOriginalFlight);
        }
        finally
        {
            firstResult.TrySetException(new InvalidOperationException("layout"));
            SingleFlightDownload.TestOnlyStoppingJoinObserved = null;
        }
    }

    [Fact]
    public async Task CanceledRetryAfterAStoppedFlightFails_DoesNotStartAReplacement()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var firstResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;

        Task Start(CancellationToken _)
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.TrySetResult();
                return firstResult.Task;
            }

            return Task.CompletedTask;
        }

        using var firstCaller = new CancellationTokenSource();
        var first = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, firstCaller.Token, TimeSpan.FromMinutes(30));
        await started.Task.WaitAsync(StepTimeout);
        firstCaller.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => first);
        firstResult.TrySetException(new InvalidOperationException("layout"));

        using var retryCaller = new CancellationTokenSource();
        retryCaller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SingleFlightDownload.RunAsync(inFlight, "asset", Start, retryCaller.Token, TimeSpan.FromMinutes(30)));
        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task CancelingTheJoinerFirst_StopsTheTransferWhenThePublisherCancels()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken transfer = default;

        Task Start(CancellationToken token)
        {
            transfer = token;
            started.TrySetResult();
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        }

        using var publisher = new CancellationTokenSource();
        using var joiner = new CancellationTokenSource();
        var first = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, publisher.Token, TimeSpan.FromMinutes(30));
        var second = SingleFlightDownload.RunAsync(
            inFlight, "asset", Start, joiner.Token, TimeSpan.FromMinutes(30));
        await started.Task.WaitAsync(StepTimeout);
        joiner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.False(transfer.IsCancellationRequested);
        publisher.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(StepTimeout));
        Assert.True(transfer.IsCancellationRequested);
    }

    [Fact]
    public async Task PublisherCanceledBeforeStartup_StillRunsForAdmittedWaiter()
    {
        var flights = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var publisher = new CancellationTokenSource();
        SingleFlightDownload.TestOnlyBeforeObserve = release.Task;
        try
        {
            var first = SingleFlightDownload.RunAsync(flights, "asset", token =>
            {
                token.ThrowIfCancellationRequested();
                attempts++;
                return Task.CompletedTask;
            }, publisher.Token, StepTimeout);
            var joined = SingleFlightDownload.RunAsync(flights, "asset",
                _ => throw new InvalidOperationException("Unexpected replacement"), operationTimeout: StepTimeout);
            publisher.Cancel();
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(StepTimeout));
            await joined.WaitAsync(StepTimeout);
            Assert.Equal(1, attempts);
            Assert.Empty(flights);
        }
        finally
        {
            release.TrySetResult();
            SingleFlightDownload.TestOnlyBeforeObserve = null;
        }
    }

    [Fact]
    public async Task WaitOnlyPublisherCanceledAfterPublication_KeepsOneSharedTransfer()
    {
        var flights = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        Task Start(CancellationToken token)
        {
            Assert.False(token.CanBeCanceled);
            attempts++;
            return finish.Task;
        }

        using var publisher = new CancellationTokenSource();
        SingleFlightDownload.TestOnlyBeforeObserve = release.Task;
        try
        {
            var first = SingleFlightDownload.RunAsync(flights, "asset", Start, publisher.Token);
            Assert.Single(flights);
            publisher.Cancel();
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(StepTimeout));
            Assert.Single(flights);
            Assert.Equal(1, attempts);
            var second = SingleFlightDownload.RunAsync(flights, "asset", Start);
            finish.TrySetResult();
            await second.WaitAsync(StepTimeout);
            Assert.Equal(1, attempts);
            Assert.Empty(flights);
        }
        finally
        {
            release.TrySetResult();
            finish.TrySetResult();
            SingleFlightDownload.TestOnlyBeforeObserve = null;
        }
    }

    [Fact]
    public async Task DeadlineThenPublisherCancelBeforeStart_ReleasesSlotForRetry()
    {
        var flights = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>();
        var clock = new ManualTimeProvider();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        Task Start(CancellationToken _) { attempts++; return Task.CompletedTask; }
        using var caller = new CancellationTokenSource();
        SingleFlightDownload.TestOnlyTimeProvider = clock;
        SingleFlightDownload.TestOnlyBeforeObserve = release.Task;
        try
        {
            var first = SingleFlightDownload.RunAsync(flights, "asset", Start, caller.Token, StepTimeout);
            clock.Advance(StepTimeout);
            caller.Cancel();
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(StepTimeout));
            Assert.Empty(flights);
            Assert.Equal(0, attempts);
            await SingleFlightDownload.RunAsync(flights, "asset", Start, operationTimeout: StepTimeout)
                .WaitAsync(StepTimeout);
            Assert.Equal(1, attempts);
        }
        finally
        {
            release.TrySetResult();
            SingleFlightDownload.TestOnlyBeforeObserve = null;
            SingleFlightDownload.TestOnlyTimeProvider = null;
        }
    }

    [Fact]
    public async Task StoppingRetryBeforeWorkStarts_DoesNotRunTheFactory()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawStopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        SingleFlightDownload.TestOnlyObserveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyBeforeObserve = release.Task;
        SingleFlightDownload.TestOnlyStoppingJoinObserved = () => sawStopping.TrySetResult();

        Task Start(CancellationToken _)
        {
            Interlocked.Increment(ref attempts);
            return Task.CompletedTask;
        }

        try
        {
            using var publisher = new CancellationTokenSource();
            var first = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, publisher.Token, TimeSpan.FromMinutes(30));
            await SingleFlightDownload.TestOnlyObserveEntered!.Task.WaitAsync(StepTimeout);
            publisher.Cancel();
            var retry = SingleFlightDownload.RunAsync(
                inFlight, "asset", Start, CancellationToken.None, TimeSpan.FromMinutes(30));
            await sawStopping.Task.WaitAsync(StepTimeout);
            Assert.Equal(0, Volatile.Read(ref attempts));
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await retry.WaitAsync(StepTimeout);
            Assert.Equal(1, Volatile.Read(ref attempts));
        }
        finally
        {
            release.TrySetResult();
            SingleFlightDownload.TestOnlyObserveEntered = null;
            SingleFlightDownload.TestOnlyBeforeObserve = null;
            SingleFlightDownload.TestOnlyStoppingJoinObserved = null;
        }
    }

    [Fact]
    public async Task FailedSharedOperation_IsRemovedSoRetryCanStart()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var attempts = 0;

        Task Start(CancellationToken _)
        {
            return Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new InvalidOperationException("first failure"))
                : Task.CompletedTask;
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SingleFlightDownload.RunAsync(inFlight, "asset", Start));
        Assert.Equal("first failure", ex.Message);
        Assert.True(inFlight.IsEmpty);

        await SingleFlightDownload.RunAsync(inFlight, "asset", Start);

        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task SynchronousFactoryFailure_IsRemovedSoRetryCanStart()
    {
        var inFlight = new ConcurrentDictionary<string, SingleFlightDownload.DownloadFlight>(StringComparer.OrdinalIgnoreCase);
        var attempts = 0;

        Task Start(CancellationToken _)
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("sync failure");
            }

            return Task.CompletedTask;
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SingleFlightDownload.RunAsync(inFlight, "asset", Start));
        Assert.Equal("sync failure", ex.Message);
        Assert.True(inFlight.IsEmpty);

        await SingleFlightDownload.RunAsync(inFlight, "asset", Start);

        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            if (condition())
            {
                return;
            }

            // slopwatch-ignore: SW004 Test delay is an intentional bounded async wait; replacing it would change the scenario under test.
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
