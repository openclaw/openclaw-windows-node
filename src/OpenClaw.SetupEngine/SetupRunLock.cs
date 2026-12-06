namespace OpenClaw.SetupEngine;

/// <summary>
/// Admission for one setup or uninstall run. Holds the per-profile run lock
/// (<c>dataDir\setup.lock</c>) and the shared-target lock (<c>localDataDir\setup-target.lock</c>).
/// Profiles with different OPENCLAW_TRAY_DATA_DIR values share the app identity's WSL distro,
/// Local AI files, and local setup directory, so the target lock serializes setup, uninstall,
/// and setup windows across profiles. It also excludes a running tray, which holds a
/// <see cref="SetupTargetLease"/> on the same file for its whole lifetime, because the profile
/// mutex does not identify the target. A different local data directory with the same distro
/// name is not serialized here; <see cref="CleanupStaleDistroStep"/>'s path-bound ownership
/// check refuses that distro instead. Callers re-check replacement admission after acquiring it.
/// </summary>
public sealed class SetupRunLock : IDisposable
{
    private const string RunLockFileName = "setup.lock";

    /// <summary>Shared-target file a running tray leases and a setup run opens exclusively.</summary>
    public const string TargetLockFileName = "setup-target.lock";

    private readonly FileStream _runStream;
    private readonly string _runPath;
    private readonly FileStream _targetStream;
    private readonly string _targetPath;

    private SetupRunLock(FileStream runStream, string runPath, FileStream targetStream, string targetPath)
    {
        _runStream = runStream;
        _runPath = runPath;
        _targetStream = targetStream;
        _targetPath = targetPath;
    }

    public static bool TryAcquire(string dataDir, string localDataDir, out SetupRunLock? runLock, out string? message)
    {
        runLock = null;
        var runPath = Path.Combine(dataDir, RunLockFileName);
        if (!TryOpen(
                dataDir,
                runPath,
                $"Another OpenClaw setup run appears to be active. Wait for it to finish, then retry. Lock file: {runPath}",
                out var runStream,
                out message))
        {
            return false;
        }

        var targetPath = Path.Combine(localDataDir, TargetLockFileName);
        FileStream? targetStream;
        try
        {
            if (!TryOpen(
                    localDataDir,
                    targetPath,
                    $"OpenClaw Companion or another setup run is using the shared WSL setup data in '{localDataDir}'. " +
                    $"Quit it, or wait for the other setup run to finish, then retry. Lock file: {targetPath}",
                    out targetStream,
                    out message))
            {
                Release(runStream!, runPath);
                return false;
            }
        }
        catch
        {
            // The run lock must not outlive a failed admission.
            Release(runStream!, runPath);
            throw;
        }

        runLock = new SetupRunLock(runStream!, runPath, targetStream!, targetPath);
        return true;
    }

    private static bool TryOpen(
        string directory,
        string path,
        string busyMessage,
        out FileStream? stream,
        out string? message)
    {
        stream = null;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = $"Cannot prepare setup lock directory '{directory}': {ex.Message}";
            return false;
        }

        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            message = busyMessage;
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            message = $"Cannot create setup lock at {path}: {ex.Message}";
            return false;
        }

        try
        {
            file.SetLength(0);
            using (var writer = new StreamWriter(file, leaveOpen: true) { AutoFlush = true })
            {
                writer.WriteLine($"pid={Environment.ProcessId}");
                writer.WriteLine($"startedUtc={DateTimeOffset.UtcNow:O}");
            }
            file.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The lock must not outlive a failed admission: a retained handle would report
            // "another setup is active" for the rest of this process's life.
            file.Dispose();
            message = $"Cannot write setup lock at {path}: {ex.Message}";
            return false;
        }

        stream = file;
        message = null;
        return true;
    }

    public void Dispose()
    {
        Release(_targetStream, _targetPath);
        Release(_runStream, _runPath);
    }

    private static void Release(FileStream stream, string path)
    {
        stream.Dispose();
        try { File.Delete(path); }
        catch (Exception ex)
        {
            // Best-effort cleanup of the run-lock file. If the delete fails, the
            // next setup attempt will see an orphan lock and surface a confusing
            // "another setup active" error — surface the cause via the diagnostic
            // stderr channel so it is visible in test/CI logs.
            SetupDiagnostics.TryWriteStderrWarning($"SetupRunLock.Dispose: failed to delete lock file '{path}': {ex.GetType().Name}: {ex.Message}");
        }
    }
}
