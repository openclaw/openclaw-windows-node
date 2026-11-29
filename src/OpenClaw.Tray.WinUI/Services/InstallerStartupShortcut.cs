namespace OpenClawTray.Services;

/// <summary>
/// The Inno Setup shortcut <c>{userstartup}\{app name}.lnk</c>. Settings can remove the
/// Run key and the logon task, and this removes that shortcut when startup is turned off.
/// </summary>
internal static class InstallerStartupShortcut
{
    internal static string PathFor(string startupDirectory, string displayName) =>
        Path.Combine(startupDirectory, displayName + ".lnk");

    internal static void Remove(string startupDirectory, string displayName)
    {
        var path = PathFor(startupDirectory, displayName);
        if (File.Exists(path))
            File.Delete(path);
    }
}
