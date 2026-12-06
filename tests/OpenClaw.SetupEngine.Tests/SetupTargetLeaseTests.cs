namespace OpenClaw.SetupEngine.Tests;

/// <summary>
/// A running tray holds a shared lease on the app identity's WSL setup target, and every setup
/// or uninstall run opens that same file exclusively. Profiles differ by
/// OPENCLAW_TRAY_DATA_DIR while sharing the distro, so only the target lease can stop a
/// replacement from unregistering the distro another profile's tray is using.
/// </summary>
public class SetupTargetLeaseTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _localDir;

    public SetupTargetLeaseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"setup-target-lease-{Guid.NewGuid():N}");
        _localDir = Path.Combine(_tempDir, "local");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        // slopwatch-ignore: SW003 Test cleanup or fixture teardown is best-effort and must not hide the test outcome.
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void TryAcquire_LetsIndependentProfilesHoldTheSameTarget()
    {
        Assert.True(SetupTargetLease.TryAcquire(_localDir, out var first, out var firstMessage), firstMessage);
        using (first)
        using (SetupTargetLease.TryAcquire(_localDir, out var second, out var secondMessage) ? second : null)
        {
            Assert.True(first!.IsHeld);
            Assert.Null(secondMessage);
            Assert.NotNull(second);
            Assert.True(second!.IsHeld);
        }
    }

    [Fact]
    public void SetupRun_RefusesWhileATrayInAnotherProfileHoldsTheTarget()
    {
        Assert.True(SetupTargetLease.TryAcquire(_localDir, out var tray, out _));
        using (tray)
        {
            var otherProfileDataDir = Path.Combine(_tempDir, "automation-data");

            Assert.False(SetupRunLock.TryAcquire(otherProfileDataDir, _localDir, out var setup, out var message));
            Assert.Null(setup);
            Assert.Contains("OpenClaw Companion or another setup run", message);
            Assert.Contains(SetupTargetLease.TargetLockFileName, message);
        }
    }

    [Fact]
    public void Tray_RefusesWhileSetupHoldsTheTarget()
    {
        Assert.True(
            SetupRunLock.TryAcquire(Path.Combine(_tempDir, "data"), _localDir, out var setup, out var setupMessage),
            setupMessage);
        using (setup)
        {
            Assert.False(SetupTargetLease.TryAcquire(_localDir, out var tray, out var message));
            Assert.Null(tray);
            Assert.Contains("shared WSL setup data", message);
        }
    }

    [Fact]
    public void Tray_AcquiresAfterSetupReleasesTheTarget()
    {
        Assert.True(SetupRunLock.TryAcquire(Path.Combine(_tempDir, "data"), _localDir, out var setup, out _));
        setup!.Dispose();

        Assert.True(SetupTargetLease.TryAcquire(_localDir, out var tray, out var message), message);
        Assert.True(tray!.IsHeld);
        tray.Dispose();
        Assert.False(tray.IsHeld);
    }

    [Fact]
    public void TargetsInDifferentLocalDataDirectories_DoNotBlockEachOther()
    {
        var otherLocalDir = Path.Combine(_tempDir, "other-local");
        Assert.True(SetupTargetLease.TryAcquire(otherLocalDir, out var tray, out _));
        using (tray)
        {
            Assert.True(
                SetupRunLock.TryAcquire(Path.Combine(_tempDir, "data"), _localDir, out var setup, out var message),
                message);
            setup!.Dispose();
        }
    }

    [Fact]
    public void GetLeasePath_UsesTheSetupRunLockTargetName()
    {
        Assert.Equal(
            Path.Combine(_localDir, SetupTargetLease.TargetLockFileName),
            SetupTargetLease.GetLeasePath(_localDir));
    }
}
