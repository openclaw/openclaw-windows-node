using System.Runtime.CompilerServices;

namespace OpenClaw.Tests;

/// <summary>Gives each test host its own OpenClaw state and monitors the paths it replaced.</summary>
internal static class OpenClawStateIsolation
{
    private static readonly TimeSpan MissingStateCheckInterval = TimeSpan.FromMilliseconds(100);

    [ModuleInitializer]
    internal static void Initialize()
    {
        const string initializedKey = "OpenClaw.Tests.StateIsolation";
        if (AppContext.GetData(initializedKey) is true)
            return;

        var protectedDirectories = InheritedStateDirectories().Distinct(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        foreach (var directory in protectedDirectories)
        {
            var relative = Path.GetRelativePath(directory, Path.GetTempPath());
            if (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                throw new IOException("The temporary directory overlaps an inherited OpenClaw state directory.");
        }
        var stopWatching = protectedDirectories.Select(WatchStateDirectory).ToArray();
        var home = Directory.CreateTempSubdirectory("openclaw-test-home-").FullName;

        Environment.SetEnvironmentVariable("OPENCLAW_STATE_DIR", Path.Combine(home, ".openclaw"));
        Environment.SetEnvironmentVariable("OPENCLAW_HOME", home);
        Environment.SetEnvironmentVariable("HOME", home);
        Environment.SetEnvironmentVariable("USERPROFILE", home);
        AppContext.SetData(initializedKey, true);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var stop in stopWatching)
                stop();

            try { Directory.Delete(home, recursive: true); }
            // slopwatch-ignore: SW003 Temp cleanup is best-effort and must not hide the test outcome.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }

    private static IEnumerable<string> InheritedStateDirectories()
    {
        var home = ReadHome("HOME");
        var userProfile = ReadHome("USERPROFILE");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolderOption.DoNotVerify);
        var osHome = home ?? userProfile ?? (profile.Length > 0 ? profile : Environment.CurrentDirectory);
        var openClawHome = ExpandPath(ReadHome("OPENCLAW_HOME") ?? osHome, osHome);

        foreach (var candidate in new[] { home, userProfile, profile, openClawHome })
        {
            if (!string.IsNullOrEmpty(candidate))
                yield return Path.GetFullPath(Path.Combine(candidate, ".openclaw"));
        }

        var state = Environment.GetEnvironmentVariable("OPENCLAW_STATE_DIR");
        if (!string.IsNullOrWhiteSpace(state))
            yield return ExpandPath(state.Trim(), openClawHome);
    }

    private static string? ReadHome(string name)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        return value is null or "" or "null" or "undefined" ? null : value;
    }

    private static string ExpandPath(string path, string home) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path == "~" ? home
            : path.Length >= 2 && path[0] == '~' &&
              (path[1] == Path.DirectorySeparatorChar || path[1] == Path.AltDirectorySeparatorChar)
                ? Path.Combine(home, path[2..])
                : path));

    private static Action WatchStateDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        var exists = Directory.Exists(directory);
        if (!exists && !Directory.Exists(parent))
        {
            // The direct parent cannot be watched yet. Check the state path itself without
            // subscribing to an unrelated ancestor tree.
            void CheckForCreation(object? _)
            {
                if (Directory.Exists(directory) || File.Exists(directory))
                    Fail(directory);
            }

            var timer = new Timer(CheckForCreation, null, MissingStateCheckInterval, MissingStateCheckInterval);
            return () =>
            {
                timer.Dispose();
                CheckForCreation(null);
            };
        }

        // Watch the state directory entry too. A watcher on the directory sees only its contents.
        var entry = parent is null ? null : Watch(parent, false, Path.GetFileName(directory));

        // Approvals are the Companion's writes into an ambient OpenClaw state directory.
        // An independent Gateway can update its own logs and sessions while tests run.
        var approvals = exists ? Watch(directory, true,
            "exec-approvals.json", "exec-approvals.json.migrated*", ".exec-approvals-*.tmp") : null;

        if (Directory.Exists(directory) != exists)
            Fail(directory);

        return () =>
        {
            approvals?.Dispose();
            entry?.Dispose();
        };
    }

    private static FileSystemWatcher Watch(string parent, bool watchContents, params string[] filters)
    {
        var watcher = new FileSystemWatcher(parent)
        {
            NotifyFilter = watchContents
                ? NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                : NotifyFilters.FileName | NotifyFilters.DirectoryName,
        };
        foreach (var filter in filters)
            watcher.Filters.Add(filter);

        void OnChange(object sender, FileSystemEventArgs change) => Fail(change.FullPath);

        watcher.Created += OnChange;
        watcher.Deleted += OnChange;
        watcher.Renamed += OnChange;
        if (watchContents)
            watcher.Changed += OnChange;
        watcher.Error += (_, error) =>
            Environment.FailFast("The OpenClaw test state monitor stopped.", error.GetException());
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    // These callbacks run outside xUnit. Fail the host so a passing test cannot hide an escape.
    private static void Fail(string path) =>
        Environment.FailFast($"OpenClaw state changed outside the test profile: {path}");
}
