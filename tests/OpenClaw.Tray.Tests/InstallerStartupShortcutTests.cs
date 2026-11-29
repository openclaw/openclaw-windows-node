using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public sealed class InstallerStartupShortcutTests : IDisposable
{
    private readonly string _startupDirectory = Path.Combine(
        Path.GetTempPath(), "oc-startup-" + Guid.NewGuid().ToString("n"));

    public InstallerStartupShortcutTests() => Directory.CreateDirectory(_startupDirectory);

    public void Dispose() => Directory.Delete(_startupDirectory, recursive: true);

    [Fact]
    public void Remove_DeletesOnlyTheNamedInstallerShortcut()
    {
        var ours = InstallerStartupShortcut.PathFor(_startupDirectory, "OpenClaw Companion");
        var other = InstallerStartupShortcut.PathFor(_startupDirectory, "OpenClaw Companion (Dev)");
        File.WriteAllText(ours, "shortcut");
        File.WriteAllText(other, "keep");

        InstallerStartupShortcut.Remove(_startupDirectory, "OpenClaw Companion");

        Assert.False(File.Exists(ours));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Remove_MissingShortcutDoesNotThrow() =>
        InstallerStartupShortcut.Remove(_startupDirectory, "OpenClaw Companion");
}
