using System.Runtime.InteropServices;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.SetupEngine.Tests;

public sealed class LocalAiHardwareProbeCacheTests
{
    [Fact]
    public async Task DiskShortageIsReprobedWhenSetupIsRevisited()
    {
        const long gib = 1024L * 1024 * 1024;
        var lowDisk = new HostHardwareInfo(Architecture.X64, 32 * gib, 24 * gib,
            [new(GpuVendor.Nvidia, "Synthetic 8 GiB GPU", 8 * gib, 8 * gib,
                CudaMajorVersion: 13, StableId: "fixture-gpu")], false, new(4 * gib, 4 * gib, true));
        var calls = 0;
        var cache = new LocalAiHardwareProbeCache(() => Interlocked.Increment(ref calls) == 1
            ? lowDisk : lowDisk with { LocalAiDiskSpace = new(16 * gib, 16 * gib, true) });
        Assert.False(LocalInferenceEligibility.Evaluate(await cache.GetAsync()).CanInstall);
        Assert.True(LocalInferenceEligibility.Evaluate(await cache.GetAsync()).CanInstall);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DriverThatNeedsAnUpdateIsReprobedWhenSetupIsRevisited()
    {
        // The 32 GB RTX Spark defaults to Inkling 2 Mini, whose runtime needs CUDA 13.5.
        // A driver update happens outside setup, so the stale 13.4 result must not be reused.
        const long gib = 1024L * 1024 * 1024;
        var oldDriver = new HostHardwareInfo(Architecture.Arm64, 32 * gib, 24 * gib,
            [new(GpuVendor.Nvidia, "NVIDIA RTX Spark N1X", 30 * gib, 30 * gib,
                CudaMajorVersion: 13, StableId: "fixture-spark", CudaMinorVersion: 4)], false);
        HostHardwareInfo updatedDriver = oldDriver with
        {
            Gpus = [oldDriver.Gpus[0] with { CudaMinorVersion = 5 }],
        };
        var calls = 0;
        var cache = new LocalAiHardwareProbeCache(() =>
            Interlocked.Increment(ref calls) == 1 ? oldDriver : updatedDriver);

        Assert.Equal(LocalInferenceEligibilityFailureCode.DriverCudaVersionTooOld,
            LocalInferenceEligibility.Evaluate(await cache.GetAsync()).FailureCode);
        Assert.True(LocalInferenceEligibility.Evaluate(await cache.GetAsync()).CanInstall);
        Assert.Same(updatedDriver, await cache.GetAsync());
        Assert.Equal(2, calls);
    }

    private static readonly HostHardwareInfo Complete = new(Architecture.X64, 128L << 30, 96L << 30,
        [new(GpuVendor.Nvidia, "Synthetic GPU", 48L << 30, 44L << 30,
            DriverVersion: "999.0", CudaMajorVersion: 13, StableId: "fixture-gpu")], false);

    [Fact]
    public async Task IncompleteFactsAreReprobedWithoutAnExplicitRefreshThenCompleteFactsAreReused()
    {
        var incomplete = new HostHardwareInfo(Architecture.X64, null, null,
            [new(GpuVendor.Nvidia, "Synthetic incomplete GPU")], false);
        Assert.Equal(LocalInferenceEligibilityFailureCode.HardwareFactsIncomplete,
            LocalInferenceEligibility.Evaluate(incomplete).FailureCode);
        var calls = 0;
        var cache = new LocalAiHardwareProbeCache(() =>
            Interlocked.Increment(ref calls) == 1 ? incomplete : Complete);
        var first = cache.GetAsync();
        Assert.Same(incomplete, await first);
        var retry = cache.GetAsync();
        Assert.NotSame(first, retry);
        Assert.Same(Complete, await retry);
        Assert.Same(retry, cache.GetAsync());
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FaultedOrCancelledProbeDoesNotPoisonTheWindowCache(bool cancelled)
    {
        var calls = 0;
        var cache = new LocalAiHardwareProbeCache(() =>
        {
            if (Interlocked.Increment(ref calls) > 1) return Complete;
            if (cancelled) throw new OperationCanceledException();
            throw new InvalidOperationException("Synthetic probe failure");
        });
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetAsync());
        else await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync());
        Assert.Same(Complete, await cache.GetAsync());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task PendingProbeIsSharedAndExplicitRefreshCreatesANewProbe()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var cache = new LocalAiHardwareProbeCache(() =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("The test probe was not released.");
            return Complete;
        });
        var first = cache.GetAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(first, cache.GetAsync());
            Assert.Equal(1, calls);
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var refreshed = cache.GetAsync(forceRefresh: true);
        Assert.NotSame(first, refreshed);
        Assert.Same(Complete, await refreshed);
        Assert.Equal(2, calls);
    }
}
