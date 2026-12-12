// <summary>
// Shared, target-wide admission for the app-owned WSL setup target. A running tray holds one
// shared lease for its lifetime and SetupRunLock opens the same file exclusively for setup,
// uninstall and setup windows, so replacement admission follows the WSL target instead of the
// profile. OpenClaw profiles with different OPENCLAW_TRAY_DATA_DIR values still share the app
// identity's distro and local setup directory, which is why the profile mutex alone cannot
// protect a running tray.
// Usage:
//   // Tray lifetime, any profile: hold the lease while running normally.
//   if (SetupTargetLease.TryAcquire(localDataDir, out var lease, out var message)) { ... }
//   lease?.Dispose(); // release while this process runs setup, then acquire again
// </summary>
namespace OpenClaw.SetupEngine;

/// <summary>
/// Holds a shared lease on <c>localDataDir\setup-target.lock</c>, so every setup and uninstall
/// run for the same WSL target refuses while a tray holds it.
/// </summary>
public sealed class SetupTargetLease : IDisposable
{
    /// <summary>Shared-target file a running tray leases and a setup run opens exclusively.</summary>
    public const string TargetLockFileName = "setup-target.lock";

    private FileStream? _stream;

    private SetupTargetLease(FileStream stream) => _stream = stream;

    /// <summary>True while this process holds the shared lease.</summary>
    public bool IsHeld => _stream is not null;

    /// <summary>Gets the lease file a setup run opens exclusively.</summary>
    public static string GetLeasePath(string localDataDir) =>
        Path.Combine(localDataDir, TargetLockFileName);

    /// <summary>
    /// Takes the shared lease. Trays in independent profiles coexist because every lease shares
    /// the file, while <see cref="SetupRunLock"/> opens the same path with no sharing at all.
    /// </summary>
    public static bool TryAcquire(string localDataDir, out SetupTargetLease? lease, out string? message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localDataDir);
        lease = null;
        var path = GetLeasePath(localDataDir);
        try
        {
            Directory.CreateDirectory(localDataDir);
            lease = new SetupTargetLease(new FileStream(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite));
            message = null;
            return true;
        }
        catch (IOException ex)
        {
            message =
                $"Another OpenClaw session is changing the shared WSL setup data in '{localDataDir}'. " +
                $"Quit it, or wait for setup to finish, then retry. Lock file: {path} ({ex.Message})";
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            message = $"Cannot hold the shared setup target lease '{path}': {ex.Message}";
            return false;
        }
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        stream?.Dispose();
    }
}
