using OpenClawTray;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// The tray's single-instance mutex admits exactly one process per data directory.
/// These tests pin both concurrent-start orders, because headless setup can replace
/// app-owned state and must never overlap a running tray.
/// </summary>
public sealed class TrayInstanceLockTests
{
    [Fact]
    public void GetMutexName_SuffixesIsolatedDataDirectoriesStably()
    {
        var first = TrayInstanceLock.GetMutexName(@"C:\data\a");

        Assert.Equal(first, TrayInstanceLock.GetMutexName(@"C:\data\a"));
        Assert.NotEqual(first, TrayInstanceLock.GetMutexName(@"C:\data\b"));
        Assert.StartsWith($"{AppIdentity.MutexBaseName}-", first, StringComparison.Ordinal);
        Assert.Equal(AppIdentity.MutexBaseName, TrayInstanceLock.GetMutexName(null));
        Assert.Equal(AppIdentity.MutexBaseName, TrayInstanceLock.GetMutexName(""));
    }

    [Fact]
    public void GetMutexName_NormalizesEquivalentSpellingsOfOneDataDirectory()
    {
        var canonical = TrayInstanceLock.GetMutexName(@"C:\Data\Profiles\Automation");

        Assert.Equal(canonical, TrayInstanceLock.GetMutexName(@"c:\data\profiles\automation"));
        Assert.Equal(canonical, TrayInstanceLock.GetMutexName(@"C:\Data\Profiles\Automation\"));
        Assert.Equal(canonical, TrayInstanceLock.GetMutexName(@"C:\Data\Other\..\Profiles\Automation"));
        Assert.NotEqual(canonical, TrayInstanceLock.GetMutexName(@"C:\Data\Profiles\Other"));
    }

    /// <summary>Order 1: a tray owns the mutex first; setup must refuse instead of running.</summary>
    [Fact]
    public void TryAcquire_WhenTrayAlreadyOwnsMutex_ReportsAlreadyInUseWithoutTakingIt()
    {
        var dataDirOverride = NewIsolatedDataDir();
        using var tray = new Mutex(true, TrayInstanceLock.GetMutexName(dataDirOverride), out var createdNew);
        Assert.True(createdNew);

        var result = TrayInstanceLock.TryAcquire(dataDirOverride, out var setupLock, out var reason);

        Assert.Equal(TrayInstanceLockResult.AlreadyInUse, result);
        Assert.Null(setupLock);
        Assert.Null(reason);
    }

    /// <summary>Order 2: setup owns the mutex first; normal startup sees an existing instance.</summary>
    [Fact]
    public void TryAcquire_WhenSetupOwnsMutex_BlocksNormalStartupUntilSetupReleases()
    {
        var dataDirOverride = NewIsolatedDataDir();
        var name = TrayInstanceLock.GetMutexName(dataDirOverride);

        Assert.Equal(
            TrayInstanceLockResult.Acquired,
            TrayInstanceLock.TryAcquire(dataDirOverride, out var setupLock, out var reason));
        Assert.Null(reason);

        using (setupLock!)
        {
            using var trayAttempt = new Mutex(true, name, out var createdNew);
            Assert.False(createdNew);
        }

        // Setup has exited, so normal startup can own the name again.
        using var afterSetup = new Mutex(true, name, out var recreated);
        Assert.True(recreated);
    }

    private static string NewIsolatedDataDir()
        => Path.Combine(Path.GetTempPath(), $"openclaw-instance-lock-{Guid.NewGuid():N}");
}
