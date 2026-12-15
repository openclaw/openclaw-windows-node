using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.Shared.IO;
using System.Runtime.InteropServices;

namespace OpenClaw.Shared.Inference;

/// <summary>Installation destinations, including whether their budgets consume the same volume.</summary>
public sealed record LocalAiDiskSpaceInfo(long RuntimeAvailableBytes, long ModelCacheAvailableBytes, bool SharesVolume)
{
    public long AvailableBytes => Math.Min(RuntimeAvailableBytes, ModelCacheAvailableBytes);

    /// <summary>The free space to report: both needs on a shared volume, otherwise the larger one.</summary>
    public long RequiredBytes(long runtimeBytes, long modelCacheBytes) =>
        SharesVolume ? checked(runtimeBytes + modelCacheBytes) : Math.Max(runtimeBytes, modelCacheBytes);

    /// <summary>Whether each destination has room for its own files, added together when they share a volume.</summary>
    public bool Fits(long runtimeBytes, long modelCacheBytes) =>
        SharesVolume
            ? AvailableBytes >= checked(runtimeBytes + modelCacheBytes)
            : RuntimeAvailableBytes >= runtimeBytes && ModelCacheAvailableBytes >= modelCacheBytes;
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
        Func<string, (string Id, long AvailableBytes)>? readVolume = null)
    {
        readVolume ??= ReadVolume;
        var runtime = readVolume(ExistingDirectory(runtimeRoot));
        var cache = readVolume(ExistingDirectory(cacheRoot));
        return new(runtime.AvailableBytes, cache.AvailableBytes,
            string.Equals(runtime.Id, cache.Id, StringComparison.OrdinalIgnoreCase));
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

    private static (string Id, long AvailableBytes) ReadVolume(string directory)
    {
        // Resolve the directory first: a folder mount need not be on its drive letter's volume.
        string resolved = WindowsExistingPathResolver.ResolveVolumeGuidPath(directory);
        if (!GetDiskFreeSpaceExW(resolved, out ulong available, out _, out _) || available > long.MaxValue)
            throw new IOException("Could not determine available Local AI disk space.");
        return (Path.GetPathRoot(resolved)!, (long)available);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);
}
