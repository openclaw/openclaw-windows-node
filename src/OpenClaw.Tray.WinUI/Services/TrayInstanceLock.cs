using System.Security.Cryptography;
using System.Text;

namespace OpenClawTray.Services;

/// <summary>
/// Owns the tray's single-instance mutex name and its one-owner admission. Normal startup
/// and <c>--headless-setup</c> take the same mutex, so headless setup cannot overlap a
/// running tray and a tray cannot start while setup is changing app-owned state.
/// </summary>
/// <remarks>
/// <para>Normal startup names the mutex with <see cref="GetMutexName"/>, creates it with
/// initial ownership, and keeps it alive for the app lifetime.</para>
/// <para>Headless setup calls <see cref="TryAcquire"/>, keeps the returned mutex alive until
/// the process exits, and refuses to run when the name is already in use.</para>
/// </remarks>
internal static class TrayInstanceLock
{
    /// <summary>
    /// Mutex name for normal startup and headless setup. An isolated data directory gets a
    /// stable SHA-256 suffix so test/dev runs do not collide with the user's tray;
    /// <see cref="string.GetHashCode()"/> is randomized per process, so it cannot be used.
    /// The bare name stays the installer's <c>AppMutex</c> for production installs.
    /// </summary>
    internal static string GetMutexName(string? dataDirOverride)
    {
        if (string.IsNullOrEmpty(dataDirOverride))
            return AppIdentity.MutexBaseName;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeDataDirKey(dataDirOverride)));
        return $"{AppIdentity.MutexBaseName}-{Convert.ToHexString(hash, 0, 4)}";
    }

    /// <summary>
    /// One profile must produce one name: the same directory spelled with different casing, a
    /// trailing separator, or relative segments otherwise yields a second mutex for the same
    /// state. Unresolvable input still gets a stable name from its raw spelling.
    /// </summary>
    private static string NormalizeDataDirKey(string dataDirOverride)
    {
        try
        {
            var full = Path.GetFullPath(dataDirOverride)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.Length == 0 ? dataDirOverride : full.ToUpperInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return dataDirOverride;
        }
    }

    /// <summary>
    /// Takes the single-instance mutex with initial ownership. The returned mutex must stay
    /// referenced until process exit; disposing it releases the name for a later tray.
    /// </summary>
    internal static TrayInstanceLockResult TryAcquire(
        string? dataDirOverride, out Mutex? mutex, out string? unavailableReason)
    {
        var name = GetMutexName(dataDirOverride);
        bool createdNew;
        try
        {
            mutex = new Mutex(initiallyOwned: true, name, out createdNew);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            mutex = null;
            unavailableReason = $"{name}: {ex.Message}";
            return TrayInstanceLockResult.Unavailable;
        }

        if (createdNew)
        {
            unavailableReason = null;
            return TrayInstanceLockResult.Acquired;
        }

        // The name exists, so another process owns it. This handle is not owned and only
        // keeps the object alive, which would outlive the running tray's exit.
        mutex.Dispose();
        mutex = null;
        unavailableReason = null;
        return TrayInstanceLockResult.AlreadyInUse;
    }
}

internal enum TrayInstanceLockResult
{
    /// <summary>This process took the name and must keep the mutex alive until exit.</summary>
    Acquired,

    /// <summary>Another process (normal startup or setup) owns the name.</summary>
    AlreadyInUse,

    /// <summary>The mutex could not be created; see the reported reason.</summary>
    Unavailable
}
