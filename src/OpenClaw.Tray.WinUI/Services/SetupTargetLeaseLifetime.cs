// <summary>
// Owns the tray process's shared lease on the app identity's WSL setup target for the lifetime of
// the app. Normal operation holds the lease so a headless setup or uninstall run in another
// profile refuses to replace the distro this tray is using. Any operation that needs the target
// exclusively (an in-process setup window, a child uninstall process) suspends the lease; the
// lease is retaken when the last suspension ends.
//
// Usage:
//   var lifetime = new SetupTargetLeaseLifetime(localDataDir);
//   if (!lifetime.TryEnsureHeld(out var message)) { /* retry later */ }
//   using (lifetime.Suspend())
//   {
//       // run setup or the uninstall child that opens the target exclusively
//   }
//   lifetime.Dispose();
// </summary>
namespace OpenClawTray.Services;

/// <summary>
/// Thread-safe owner of the tray's <see cref="OpenClaw.SetupEngine.SetupTargetLease"/>.
/// Suspensions are counted, so concurrent exclusive operations cannot reacquire the lease
/// underneath each other, and the lease is only retaken once every suspension has ended.
/// </summary>
internal sealed class SetupTargetLeaseLifetime : IDisposable
{
    private readonly string _localDataDir;
    private readonly object _gate = new();
    private OpenClaw.SetupEngine.SetupTargetLease? _lease;
    private int _suspensions;
    private bool _disposed;

    public SetupTargetLeaseLifetime(string localDataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localDataDir);
        _localDataDir = localDataDir;
    }

    /// <summary>True while this process holds the shared lease.</summary>
    public bool IsHeld
    {
        get
        {
            lock (_gate)
                return _lease is { IsHeld: true };
        }
    }

    /// <summary>True while an exclusive operation has released the shared lease.</summary>
    public bool IsSuspended
    {
        get
        {
            lock (_gate)
                return _suspensions > 0;
        }
    }

    /// <summary>
    /// Takes the shared lease unless an exclusive operation currently owns the target.
    /// A failed acquisition leaves no lease; callers decide whether to retry.
    /// </summary>
    public bool TryEnsureHeld(out string? message)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                message = "The shared WSL setup target lease owner has been disposed.";
                return false;
            }

            if (_lease is { IsHeld: true })
            {
                message = null;
                return true;
            }

            if (_suspensions > 0)
            {
                message = "The shared WSL setup target is released for an exclusive setup or uninstall operation.";
                return false;
            }

            return OpenClaw.SetupEngine.SetupTargetLease.TryAcquire(_localDataDir, out _lease, out message);
        }
    }

    /// <summary>
    /// Releases the shared lease for the duration of an exclusive operation. Dispose the returned
    /// handle to end the suspension; the lease is retaken when it was the last one.
    /// </summary>
    public IDisposable Suspend()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SetupTargetLeaseLifetime));

            _suspensions++;
            _lease?.Dispose();
            _lease = null;
        }

        return new Suspension(this);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _lease?.Dispose();
            _lease = null;
        }
    }

    private void EndSuspension()
    {
        var retake = false;
        lock (_gate)
        {
            if (_suspensions == 0)
                return;

            _suspensions--;
            retake = _suspensions == 0 && !_disposed;
        }

        // A concurrent exclusive owner may still hold the target; TryEnsureHeld reports that and
        // the caller's retry loop recovers.
        if (retake)
            TryEnsureHeld(out _);
    }

    private sealed class Suspension : IDisposable
    {
        private SetupTargetLeaseLifetime? _owner;

        public Suspension(SetupTargetLeaseLifetime owner) => _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndSuspension();
    }
}
