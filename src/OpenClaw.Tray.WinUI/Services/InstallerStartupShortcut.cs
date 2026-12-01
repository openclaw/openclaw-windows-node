namespace OpenClawTray.Services;

/// <summary>
/// The Inno Setup shortcut <c>{userstartup}\{app name}.lnk</c>. Settings can remove the
/// Run key and the logon task, and this removes that shortcut when startup is turned off.
/// </summary>
/// <example>
/// <c>InstallerStartupShortcut.RemoveAfter(removeRunKeyAndTask, startupDirectory, AppIdentity.DisplayName)</c>
/// attempts both removals and reports a failure from either; <c>Exists</c> lets startup
/// state report a shortcut that could not be removed.
/// </example>
internal static class InstallerStartupShortcut
{
    internal static string PathFor(string startupDirectory, string displayName) =>
        Path.Combine(startupDirectory, displayName + ".lnk");

    internal static bool Exists(string startupDirectory, string displayName) =>
        File.Exists(PathFor(startupDirectory, displayName));

    internal static void Remove(string startupDirectory, string displayName)
    {
        var path = PathFor(startupDirectory, displayName);
        if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>
    /// Runs the other startup cleanup, then removes the shortcut even if that cleanup failed,
    /// so neither removal prevents the other. The first failure is rethrown.
    /// </summary>
    internal static void RemoveAfter(Action cleanup, string startupDirectory, string displayName)
    {
        try
        {
            cleanup();
        }
        catch
        {
            try { Remove(startupDirectory, displayName); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        Remove(startupDirectory, displayName);
    }
}