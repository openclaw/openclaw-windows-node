// Selects obsolete Gateway and principal profile directories without depending on WebView2.
// Usage: await ChatBrowserProfileDirectoryPruner.PruneAsync(root, identity, gateways, cleanup, warn);
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace OpenClawTray.Chat;

/// <summary>Finds and retires only profile directories that are safe to remove.</summary>
internal static class ChatBrowserProfileDirectoryPruner
{
    private static readonly object s_pruneCacheLock = new();
    private static readonly Dictionary<string, string> s_prunedRegistrySnapshots =
        new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<bool> PruneAsync(
        string root,
        ChatBrowserProfileIdentity current,
        IReadOnlySet<string> registeredGateways,
        Func<string, string, string?, Task<bool>> cleanup,
        Action<string> warn)
    {
        var cacheKey = $"{Path.GetFullPath(root)}|{current.GatewayKey}";
        var registrySnapshot = string.Join(
            "\n", registeredGateways.OrderBy(gateway => gateway, StringComparer.Ordinal));
        var pruneSnapshot = $"{current.EnvironmentKey}\n{registrySnapshot}";
        lock (s_pruneCacheLock)
        {
            if (s_prunedRegistrySnapshots.TryGetValue(cacheKey, out var previousSnapshot) &&
                string.Equals(previousSnapshot, pruneSnapshot, StringComparison.Ordinal))
                return true;
        }

        var completed = await PruneUncachedAsync(
            root, current, registeredGateways, cleanup, warn).ConfigureAwait(true);
        if (completed)
        {
            lock (s_pruneCacheLock)
                s_prunedRegistrySnapshots[cacheKey] = pruneSnapshot;
        }
        return completed;
    }

    private static async Task<bool> PruneUncachedAsync(
        string root,
        ChatBrowserProfileIdentity current,
        IReadOnlySet<string> registeredGateways,
        Func<string, string, string?, Task<bool>> cleanup,
        Action<string> warn)
    {
        var completed = true;
        if (!registeredGateways.Contains(current.GatewayKey))
            return true;

        if (!Directory.Exists(root) || !IsSafeDirectory(root, warn, ref completed))
            return completed;

        string[] gatewayDirectories;
        try
        {
            gatewayDirectories = await Task.Run(() =>
                Directory.EnumerateDirectories(root).ToArray())
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn($"[ChatBrowser] Obsolete browser profiles could not be enumerated: {ex.GetType().Name}");
            return false;
        }

        foreach (var gatewayDirectory in gatewayDirectories)
        {
            var gatewayKey = Path.GetFileName(gatewayDirectory);
            if (!ChatBrowserProfileIdentity.IsGatewayKey(gatewayKey) ||
                !IsSafeDirectory(gatewayDirectory, warn, ref completed))
                continue;

            if (!registeredGateways.Contains(gatewayKey))
            {
                completed &= await cleanup(gatewayDirectory, gatewayKey, null).ConfigureAwait(true);
                continue;
            }

            if (!string.Equals(gatewayKey, current.GatewayKey, StringComparison.Ordinal))
                continue;

            string[] principalDirectories;
            try
            {
                principalDirectories = await Task.Run(() =>
                    Directory.EnumerateDirectories(gatewayDirectory).ToArray()).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warn($"[ChatBrowser] Obsolete browser profiles could not be enumerated: {ex.GetType().Name}");
                completed = false;
                continue;
            }

            foreach (var principalDirectory in principalDirectories)
            {
                if (!IsSafeDirectory(principalDirectory, warn, ref completed))
                    continue;

                var principalKey = Path.GetFileName(principalDirectory);
                if (!string.Equals(principalKey, current.PrincipalKey, StringComparison.Ordinal))
                    completed &= await cleanup(principalDirectory, gatewayKey, principalKey).ConfigureAwait(true);
            }
        }

        return completed;
    }

    private static bool IsSafeDirectory(string path, Action<string> warn, ref bool completed)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0)
                return false;
            if ((attributes & FileAttributes.ReparsePoint) == 0)
                return true;

            warn($"[ChatBrowser] Skipping profile cleanup through a reparse point: {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            completed = false;
            warn($"[ChatBrowser] Profile directory could not be inspected: {ex.GetType().Name}");
        }

        return false;
    }
}
