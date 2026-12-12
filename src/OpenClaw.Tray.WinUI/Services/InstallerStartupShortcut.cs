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
    // An unresolved Startup folder arrives as an empty string. Combining it would target a
    // relative path, so there is no shortcut to remove.
    internal static string PathFor(string startupDirectory, string displayName) =>
        Path.IsPathFullyQualified(startupDirectory)
            ? Path.Combine(startupDirectory, displayName + ".lnk")
            : throw new IOException("The Windows Startup folder is unavailable.");

    // File.Exists reports false when the path cannot be queried; an unreadable shortcut
    // may still launch the app, so only confirmed absence counts as removed.
    internal static bool Exists(string startupDirectory, string displayName)
    {
        if (!Path.IsPathFullyQualified(startupDirectory))
            return false;

        try
        {
            File.GetAttributes(PathFor(startupDirectory, displayName));
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static void Remove(string startupDirectory, string displayName)
    {
        if (!Path.IsPathFullyQualified(startupDirectory))
            return;

        try
        {
            File.Delete(PathFor(startupDirectory, displayName));
        }
        catch (DirectoryNotFoundException)
        {
        }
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