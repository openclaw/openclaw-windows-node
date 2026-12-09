using OpenClaw.SetupEngine;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// The tray holds one shared lease on the app identity's WSL setup target for its lifetime, and
/// must release it for any operation that opens that target exclusively (an in-process setup
/// window or the child uninstall process). These tests exercise the real file-sharing contract,
/// so a regression that keeps the lease during an exclusive operation, or fails to retake it
/// afterwards, fails here.
/// </summary>
public sealed class SetupTargetLeaseLifetimeTests : IDisposable
{
    private readonly string _localDataDir = Path.Combine(
        Path.GetTempPath(),
        "openclaw-lease-lifetime-" + Guid.NewGuid().ToString("N"));

    public SetupTargetLeaseLifetimeTests() => Directory.CreateDirectory(_localDataDir);

    public void Dispose()
    {
        try { Directory.Delete(_localDataDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void TryEnsureHeld_TakesTheSharedLeaseAndKeepsTheTargetExclusiveForSetup()
    {
        using var lifetime = new SetupTargetLeaseLifetime(_localDataDir);

        Assert.True(lifetime.TryEnsureHeld(out var message), message);
        Assert.True(lifetime.IsHeld);

        Assert.False(TryOpenTargetExclusively(), "A running tray must keep setup from taking the target.");
    }

    [Fact]
    public void Suspend_ReleasesTheLeaseUntilTheLastSuspensionEnds()
    {
        using var lifetime = new SetupTargetLeaseLifetime(_localDataDir);
        Assert.True(lifetime.TryEnsureHeld(out _));

        var first = lifetime.Suspend();
        var second = lifetime.Suspend();

        Assert.False(lifetime.IsHeld);
        Assert.True(lifetime.IsSuspended);
        Assert.True(TryOpenTargetExclusively(), "A suspended lease must let the exclusive owner in.");
        Assert.False(lifetime.TryEnsureHeld(out _), "A suspension must not be silently reacquired.");

        first.Dispose();
        Assert.True(lifetime.IsSuspended, "Another suspension still owns the target.");
        Assert.True(TryOpenTargetExclusively());

        second.Dispose();
        Assert.False(lifetime.IsSuspended);
        Assert.True(lifetime.IsHeld, "The last suspension must retake the shared lease.");
        Assert.False(TryOpenTargetExclusively());
    }

    [Fact]
    public void Suspend_HandleIsIdempotent()
    {
        using var lifetime = new SetupTargetLeaseLifetime(_localDataDir);
        Assert.True(lifetime.TryEnsureHeld(out _));

        var suspension = lifetime.Suspend();
        var other = lifetime.Suspend();

        suspension.Dispose();
        suspension.Dispose();

        Assert.True(lifetime.IsSuspended, "Releasing one suspension must not end the other.");
        other.Dispose();
        Assert.True(lifetime.IsHeld);
    }

    [Fact]
    public void Dispose_ReleasesTheTargetForSetup()
    {
        var lifetime = new SetupTargetLeaseLifetime(_localDataDir);
        Assert.True(lifetime.TryEnsureHeld(out _));

        lifetime.Dispose();

        Assert.True(TryOpenTargetExclusively());
    }

    private bool TryOpenTargetExclusively()
    {
        try
        {
            using var probe = new FileStream(
                SetupTargetLease.GetLeasePath(_localDataDir),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
