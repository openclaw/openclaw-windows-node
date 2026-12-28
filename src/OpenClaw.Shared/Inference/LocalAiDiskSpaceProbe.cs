using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.Shared.IO;
using System.Runtime.InteropServices;

namespace OpenClaw.Shared.Inference;

/// <summary>Required free space only for destinations that failed admission, without any paths.</summary>
public sealed record LocalAiDiskShortage(long RuntimeBytes = 0, long ModelCacheBytes = 0, long SharedBytes = 0)
{
    /// <summary>Round up for display so following the guidance always meets the byte threshold.</summary>
    public static decimal GiB(long bytes) => Math.Ceiling(bytes * 10m / (1L << 30)) / 10m;
}

/// <summary>Which installation destination lacks free space, so the user is told where to free it.</summary>
public enum LocalAiDiskShortfall
{
    None,
    /// <summary>The runtime and cache share a budget unless distinct volumes are confirmed.</summary>
    SharedVolume,
    RuntimeVolume,
    ModelCacheVolume,
    BothVolumes,
}

/// <summary>Installation destinations, including whether their budgets consume the same volume.</summary>
public sealed record LocalAiDiskSpaceInfo(long RuntimeAvailableBytes, long ModelCacheAvailableBytes, bool SharesVolume)
{
    public long AvailableBytes => Math.Min(RuntimeAvailableBytes, ModelCacheAvailableBytes);

    /// <summary>The free space to report: both needs on a shared volume, otherwise the larger one.</summary>
    public long RequiredBytes(long runtimeBytes, long modelCacheBytes) =>
        SharesVolume ? checked(runtimeBytes + modelCacheBytes) : Math.Max(runtimeBytes, modelCacheBytes);

    /// <summary>Whether each destination has room for its own files, added together when they share a volume.</summary>
    public bool Fits(long runtimeBytes, long modelCacheBytes) =>
        Shortfall(runtimeBytes, modelCacheBytes) == LocalAiDiskShortfall.None;

    /// <summary>The destination that lacks room for its own files.</summary>
    public LocalAiDiskShortfall Shortfall(long runtimeBytes, long modelCacheBytes)
    {
        if (SharesVolume)
            return AvailableBytes >= checked(runtimeBytes + modelCacheBytes)
                ? LocalAiDiskShortfall.None
                : LocalAiDiskShortfall.SharedVolume;
        bool runtimeShort = RuntimeAvailableBytes < runtimeBytes;
        bool cacheShort = ModelCacheAvailableBytes < modelCacheBytes;
        return (runtimeShort, cacheShort) switch
        {
            (true, true) => LocalAiDiskShortfall.BothVolumes,
            (true, false) => LocalAiDiskShortfall.RuntimeVolume,
            (false, true) => LocalAiDiskShortfall.ModelCacheVolume,
            _ => LocalAiDiskShortfall.None,
        };
    }
}

internal static class LocalAiDiskSpaceProbe
{
    public static LocalAiDiskSpaceInfo? TryRead(string? localDataDir)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            string runtimeRoot = localDataDir
                ?? Environment.GetEnvironmentVariable("OPENCLAW_TRAY_LOCALAPPDATA_DIR")
                ?? Environment.GetEnvironmentVariable("OPENCLAW_TRAY_LOCAL_DATA_DIR")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return ReadDestinations(runtimeRoot, HuggingFaceHubCache.ResolveCacheRoot());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static LocalAiDiskSpaceInfo ReadDestinations(string runtimeRoot, string cacheRoot,
        Func<string, string>? resolvePath = null, Func<string, long>? availableBytes = null)
    {
        resolvePath ??= directory => WindowsExistingPathResolver.ResolveVolumePath(directory);
        availableBytes ??= ReadAvailableBytes;
        string runtime = resolvePath(ExistingDirectory(runtimeRoot));
        string cache = resolvePath(ExistingDirectory(cacheRoot));
        // Even a UNC path can alias local storage. Only distinct GUIDs prove separate budgets.
        bool shared = VolumeId(runtime) is not { } runtimeId || VolumeId(cache) is not { } cacheId ||
            runtimeId == cacheId;
        return new(availableBytes(runtime), availableBytes(cache), shared);
    }

    private static Guid? VolumeId(string path)
    {
        const string prefix = @"\\?\Volume";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        int end = path.IndexOf('\\', prefix.Length);
        return end > prefix.Length && Guid.TryParseExact(path.AsSpan(prefix.Length, end - prefix.Length), "B", out var id)
            ? id : null;
    }

    private static string ExistingDirectory(string path)
    {
        string current = WindowsPathSafety.NormalizePath(path);
        while (true)
        {
            try
            {
                if (!File.GetAttributes(current).HasFlag(FileAttributes.Directory))
                    throw new IOException("The Local AI destination is not a directory.");
                return current;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                // Only missing directories can inherit a parent's volume, not inaccessible ones.
                if (Path.GetDirectoryName(current) is not { } parent)
                    throw;
                current = parent;
            }
        }
    }

    private static long ReadAvailableBytes(string directory)
    {
        if (!GetDiskFreeSpaceExW(WindowsPathSafety.EnsureTrailingDirectorySeparator(directory),
                out ulong available, out _, out _))
            throw new IOException($"Could not determine available Local AI disk space (Win32 error {Marshal.GetLastWin32Error()}).");
        if (available > long.MaxValue)
            throw new IOException("Available Local AI disk space exceeds the supported range.");
        return (long)available;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);
}
