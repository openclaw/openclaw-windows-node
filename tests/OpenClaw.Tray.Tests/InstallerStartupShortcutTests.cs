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
        var ours = Path.Combine(_startupDirectory, "OpenClaw Companion.lnk");
        var other = Path.Combine(_startupDirectory, "OpenClaw Companion (Dev).lnk");
        File.WriteAllText(ours, "shortcut");
        File.WriteAllText(other, "keep");

        InstallerStartupShortcut.Remove(_startupDirectory, "OpenClaw Companion");

        Assert.False(File.Exists(ours));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void Remove_MissingShortcutDoesNotThrow() =>
        InstallerStartupShortcut.Remove(_startupDirectory, "OpenClaw Companion");

    [Fact]
    public void Remove_LockedShortcutThrowsAndStillReportsPresent()
    {
        var path = WriteShortcut();
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => InstallerStartupShortcut.Remove(_startupDirectory, Name));
            Assert.True(InstallerStartupShortcut.Exists(_startupDirectory, Name));
        }
    }

    [Fact]
    public void RemoveAfter_FailedCleanupStillRemovesShortcutAndRethrows()
    {
        WriteShortcut();
        var failure = new InvalidOperationException("task");

        var thrown = Assert.Throws<InvalidOperationException>(() =>
            InstallerStartupShortcut.RemoveAfter(() => throw failure, _startupDirectory, Name));

        Assert.Same(failure, thrown);
        Assert.False(InstallerStartupShortcut.Exists(_startupDirectory, Name));
    }

    [Fact]
    public void RemoveAfter_LockedShortcutRunsCleanupFirstAndReportsFailure()
    {
        var path = WriteShortcut();
        var cleaned = false;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() =>
                InstallerStartupShortcut.RemoveAfter(() => cleaned = true, _startupDirectory, Name));
        }

        Assert.True(cleaned);
        Assert.True(InstallerStartupShortcut.Exists(_startupDirectory, Name));
    }

    [Fact]
    public void RemoveAfter_BothFailingKeepsTheCleanupFailure()
    {
        var path = WriteShortcut();
        var failure = new InvalidOperationException("task");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var thrown = Assert.Throws<InvalidOperationException>(() =>
                InstallerStartupShortcut.RemoveAfter(() => throw failure, _startupDirectory, Name));
            Assert.Same(failure, thrown);
        }
    }

    private const string Name = "OpenClaw Companion";

    private string WriteShortcut()
    {
        var path = InstallerStartupShortcut.PathFor(_startupDirectory, Name);
        File.WriteAllText(path, "shortcut");
        return path;
    }
}
