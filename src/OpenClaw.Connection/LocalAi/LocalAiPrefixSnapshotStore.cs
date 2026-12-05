// Selection and retention for producer-confirmed prefix-only snapshots. No "newest" restore:
// TryFind uses the exact request identity. The single writer must reserve before starting a
// bounded write; a size reported after a llama.cpp slot save is not such a reservation.
namespace OpenClaw.Connection.LocalAi;

internal sealed class LocalAiPrefixSnapshotStore(LocalAiPaths paths, int maxEntries = 4, long maxBytes = 2L << 30)
{
    internal string DirectoryFor(LocalAiPrefixSnapshot snapshot) => paths.ResolveContainedPath(
        Path.Combine("prefix-cache", snapshot.GatewayNamespace), "Gateway snapshot directory");

    private string PathFor(LocalAiPrefixSnapshot snapshot, string fileName) => paths.ResolveContainedPath(
        Path.Combine("prefix-cache", snapshot.GatewayNamespace, fileName), "Gateway snapshot file");

    internal string? TryFind(LocalAiPrefixSnapshot snapshot)
    {
        var file = new FileInfo(PathFor(snapshot, snapshot.FileName));
        return file.Exists && file.Length > 0 && file.Length <= maxBytes ? file.FullName : null;
    }

    // Caller holds exclusive ownership of this namespace through publication. Count an
    // in-progress entry too, even when replacing an existing entry atomically.
    internal bool MakeRoomFor(LocalAiPrefixSnapshot snapshot, long maximumWriteBytes)
    {
        if (maxEntries < 1 || maximumWriteBytes <= 0 || maximumWriteBytes > maxBytes) return false;
        var directory = new DirectoryInfo(DirectoryFor(snapshot));
        if (!directory.Exists) return true;
        int entriesLeft = maxEntries - 1;
        long bytesLeft = maxBytes - maximumWriteBytes;
        foreach (var file in directory.EnumerateFiles().Where(f => LocalAiPrefixSnapshot.IsOwnedFile(f.Name))
                     .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal))
        {
            string path = PathFor(snapshot, file.Name);
            if (entriesLeft > 0 && file.Length > 0 && file.Length <= bytesLeft)
            {
                entriesLeft--;
                bytesLeft -= file.Length;
            }
            else File.Delete(path);
        }
        return true;
    }
}
