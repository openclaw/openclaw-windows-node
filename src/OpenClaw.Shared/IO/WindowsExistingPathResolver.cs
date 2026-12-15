using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenClaw.Shared.IO;

/// <summary>
/// Resolves an existing file or directory through its open handle to obtain the
/// physical path behind MSIX filesystem virtualization. Callers own containment policy.
/// </summary>
public static class WindowsExistingPathResolver
{
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint VolumeNameGuid = 1;
    private const int ErrorPathNotFound = 3;
    private const int ErrorNotSupported = 50;

    public static string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
            return fullPath;

        return WindowsPathSafety.NormalizePath(NormalizeFinalPath(GetFinalPath(fullPath, 0)));
    }

    /// <summary>Resolves an existing directory for volume identification and capacity checks.</summary>
    internal static string ResolveVolumePath(string fullPath, FinalPathQuery? query = null) =>
        GetFinalPath(fullPath, VolumeNameGuid, query);

    internal delegate uint FinalPathQuery(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    private static string GetFinalPath(string fullPath, uint flags, FinalPathQuery? query = null)
    {
        using SafeFileHandle handle = Directory.Exists(fullPath)
            ? CreateFileW(
                fullPath,
                0,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero)
            : File.OpenHandle(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        if (handle.IsInvalid)
        {
            throw new IOException(
                $"The existing Windows path could not be opened (Win32 error {Marshal.GetLastWin32Error()}).");
        }

        query ??= GetFinalPathNameByHandleW;
        int capacity = 512;
        while (capacity <= 32_768)
        {
            var builder = new StringBuilder(capacity);
            uint length = query(handle, builder, (uint)builder.Capacity, flags);
            if (length == 0)
            {
                int error = Marshal.GetLastWin32Error();
                // SMB has no volume GUID. Ask the same open handle for its final DOS/UNC
                // name instead. An access failure is not an unsupported name format.
                if (flags == VolumeNameGuid && error is ErrorPathNotFound or ErrorNotSupported)
                {
                    flags = 0;
                    continue;
                }
                throw new IOException(
                    $"The existing Windows path could not be resolved (Win32 error {error}).");
            }

            if (length < builder.Capacity)
                return builder.ToString();

            capacity = checked((int)length + 1);
        }

        throw new IOException("The existing Windows path exceeded the supported length.");
    }

    private static string NormalizeFinalPath(string path)
    {
        const string extendedPrefix = @"\\?\";
        const string extendedUncPrefix = @"\\?\UNC\";
        if (path.StartsWith(extendedUncPrefix, StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[extendedUncPrefix.Length..];

        return path.StartsWith(extendedPrefix, StringComparison.OrdinalIgnoreCase)
            ? path[extendedPrefix.Length..]
            : path;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle handle,
        StringBuilder path,
        uint pathLength,
        uint flags);
}
