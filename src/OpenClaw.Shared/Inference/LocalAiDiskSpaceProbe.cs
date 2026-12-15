using OpenClaw.Shared.Inference.Catalog;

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
            var runtimeVolume = ReadVolume(runtimeRoot);
            var cacheVolume = ReadVolume(HuggingFaceHubCache.ResolveCacheRoot());
            return new(runtimeVolume.AvailableFreeSpace, cacheVolume.AvailableFreeSpace,
                string.Equals(runtimeVolume.Name, cacheVolume.Name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static DriveInfo ReadVolume(string path) =>
        new(Path.GetPathRoot(Path.GetFullPath(path))!);
}
