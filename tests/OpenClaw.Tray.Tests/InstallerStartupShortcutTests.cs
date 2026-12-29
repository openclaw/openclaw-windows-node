using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using OpenClaw.Shared;
using OpenClaw.Tray.Tests.Presentation;
using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

[SupportedOSPlatform("windows")]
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
    public void Remove_MissingStartupDirectoryDoesNotThrow() =>
        InstallerStartupShortcut.Remove(Path.Combine(_startupDirectory, "missing"), Name);

    [Theory]
    [InlineData("")]
    [InlineData("relative-startup")]
    public void UnresolvedStartupDirectoryHasNoShortcut(string startupDirectory)
    {
        InstallerStartupShortcut.Remove(startupDirectory, Name);
        Assert.False(InstallerStartupShortcut.Exists(startupDirectory, Name));
    }

    [Fact]
    public void ReconcileUnpackaged_RemovesALeftoverShortcutWhenStartupIsOff()
    {
        var path = WriteShortcut();

        var enabled = SetupStartupPolicy.ReconcileUnpackaged(false, RemoveShortcut, ex => Assert.Fail(ex.Message));

        Assert.False(enabled);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReconcileUnpackaged_LockedShortcutKeepsOffAndIsRemovedOnTheNextLaunch()
    {
        var path = WriteShortcut();
        Exception? reported = null;
        bool enabled;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            enabled = SetupStartupPolicy.ReconcileUnpackaged(false, RemoveShortcut, ex => reported = ex);
        }

        // Off stays Off, so launch persists nothing and registers no logon task or Run key.
        Assert.False(enabled);
        Assert.False(AutoStartReconciliation.ShouldPersistReconciledValue(false, false, enabled));
        Assert.IsAssignableFrom<IOException>(reported);
        Assert.True(File.Exists(path));

        Assert.False(SetupStartupPolicy.ReconcileUnpackaged(false, RemoveShortcut, ex => Assert.Fail(ex.Message)));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReconcileUnpackaged_ReadOnlyShortcutKeepsOff()
    {
        var path = WriteShortcut();
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Exception? reported = null;

            Assert.False(SetupStartupPolicy.ReconcileUnpackaged(false, RemoveShortcut, ex => reported = ex));
            Assert.IsType<UnauthorizedAccessException>(reported);
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void ReconcileUnpackaged_LeavesAnEnabledStartupUntouched()
    {
        var removed = false;

        var enabled = SetupStartupPolicy.ReconcileUnpackaged(true, () => removed = true, ex => Assert.Fail(ex.Message));

        Assert.False(removed);
        Assert.True(enabled);
    }

    [Theory]
    [InlineData(false)] // Run value and logon task confirmed gone.
    [InlineData(null)] // Windows could not say whether they survived.
    public async Task FailedOff_KeepsOffSoALaterSettingsSaveRegistersNothing(bool? registered)
    {
        var path = WriteShortcut();
        bool stored;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(RemoveShortcut);
            stored = SetupStartupPolicy.ResolveUnpackagedAfterFailedChange(false, () => registered, ShortcutExists);
        }

        Assert.False(stored);
        Assert.True(File.Exists(path));

        // Every settings save reapplies the stored preference; it must retry Off, not register On.
        var applied = new List<bool>();
        using var gate = new SemaphoreSlim(1, 1);
        await AutoStartSettingsApplier.ApplyLatestAsync(gate, () => stored, enabled =>
        {
            applied.Add(enabled);
            return Task.CompletedTask;
        });
        Assert.False(Assert.Single(applied));

        // The next launch still sees Off and retries the shortcut.
        Assert.False(SetupStartupPolicy.ReconcileUnpackaged(stored, RemoveShortcut, ex => Assert.Fail(ex.Message)));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, null, true, false)] // No answer after a failed Off: Off stands.
    [InlineData(true, null, false, true)] // No answer after a failed On: On stands.
    public void FailedChange_OnlyChecksRegistrationAndShortcutForOn(bool requested, bool? registered, bool shortcut, bool expected)
        => Assert.Equal(expected, SetupStartupPolicy.ResolveUnpackagedAfterFailedChange(requested, () => registered, () => shortcut));

    [Fact]
    public void Remove_UnqueryableShortcutThrowsAndStillReportsPresent()
    {
        var path = WriteShortcut();
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var directory = new DirectoryInfo(_startupDirectory);
        var file = new FileInfo(path);
        var denyDirectory = new FileSystemAccessRule(user,
            FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes
            | FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        var denyFile = new FileSystemAccessRule(user,
            FileSystemRights.ReadAttributes | FileSystemRights.Delete, AccessControlType.Deny);
        try
        {
            AddRule(directory, denyDirectory);
            AddRule(file, denyFile);

            // File.Exists hides this shortcut, so a precheck would skip the delete and report success.
            Assert.False(File.Exists(path));
            Assert.Throws<UnauthorizedAccessException>(() => InstallerStartupShortcut.Remove(_startupDirectory, Name));
            Assert.True(InstallerStartupShortcut.Exists(_startupDirectory, Name));
        }
        finally
        {
            RemoveRule(file, denyFile);
            RemoveRule(directory, denyDirectory);
        }
    }

    private static void AddRule(FileInfo file, FileSystemAccessRule rule)
    {
        var acl = file.GetAccessControl();
        acl.AddAccessRule(rule);
        file.SetAccessControl(acl);
    }

    private static void AddRule(DirectoryInfo directory, FileSystemAccessRule rule)
    {
        var acl = directory.GetAccessControl();
        acl.AddAccessRule(rule);
        directory.SetAccessControl(acl);
    }

    private static void RemoveRule(FileInfo file, FileSystemAccessRule rule)
    {
        var acl = file.GetAccessControl();
        acl.RemoveAccessRule(rule);
        file.SetAccessControl(acl);
    }

    private static void RemoveRule(DirectoryInfo directory, FileSystemAccessRule rule)
    {
        var acl = directory.GetAccessControl();
        acl.RemoveAccessRule(rule);
        directory.SetAccessControl(acl);
    }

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
    public void RemoveAfter_UnresolvedDirectoryStillRunsCleanup()
    {
        var cleaned = false;

        InstallerStartupShortcut.RemoveAfter(() => cleaned = true, "", Name);

        Assert.True(cleaned);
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

    [Theory]
    [InlineData(StartupTaskInspection.ExpectedEnabled, 2, false)]
    [InlineData(StartupTaskInspection.ExpectedEnabled, 2, true)]
    [InlineData(StartupTaskInspection.Absent, 0, false)]
    [InlineData(StartupTaskInspection.Absent, 0, true)]
    public async Task RefusedOff_UnrelatedSaveNeverReenablesASurvivingRegistration(
        StartupTaskInspection task, int runStatus, bool disappearsBeforeSave)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = true };
        using var store = new SettingsStore(settings, dispatcher);
        var origin = store.CreateOrigin();
        store.Update(origin, edit => edit.AutoStart = false);
        var path = WriteShortcut();
        bool? Registration() => SetupStartupPolicy.ReadUnpackagedRegistration(() => task, () => runStatus);

        var failure = Assert.Throws<AutoStartRefusedException>(() =>
            AutoStartSettingsApplier.DisableUnpackaged(() => { }, () => task, () => runStatus, _startupDirectory, Name));
        Assert.Contains("still registered", failure.Message);
        Assert.False(File.Exists(path));
        Assert.True(Registration());
        var stored = SetupStartupPolicy.ResolveUnpackagedAfterFailedChange(false, Registration, ShortcutExists);
        store.Update(origin, edit => edit.AutoStart = stored);

        if (disappearsBeforeSave)
        {
            task = StartupTaskInspection.Absent;
            runStatus = 2;
        }
        store.Update(origin, edit => edit.NotifyBuild = !settings.NotifyBuild);
        var reloaded = new SettingsManager(temp.Path);
        using var gate = new SemaphoreSlim(1, 1);
        var writes = new List<bool>();
        await AutoStartSettingsApplier.ApplyLatestAsync(gate, () => reloaded.AutoStart, value =>
        {
            writes.Add(value);
            return Task.CompletedTask;
        });
        Assert.False(Assert.Single(writes));
        Assert.False(reloaded.AutoStart);
        Assert.False(SetupStartupPolicy.ReconcileUnpackaged(reloaded.AutoStart, RemoveShortcut, ex => Assert.Fail(ex.Message)));
        using var reopenedStore = new SettingsStore(reloaded, dispatcher);
        var commands = new SelfWritingAppCommands(reopenedStore)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(Registration() is not false),
        };
        using var vm = new SettingsPageViewModel(reopenedStore, commands);
        vm.Activate(null);
        Assert.False(vm.AutoStart);
        Assert.Equal(!disappearsBeforeSave, vm.AutoStartRemovalFailed);
        task = StartupTaskInspection.Absent;
        runStatus = 2;
        commands.NotifySettingsSaved();
        Assert.False(vm.AutoStartRemovalFailed);
        Assert.Equal(0, reopenedStore.Current.Version);
    }

    [Theory]
    [InlineData(StartupTaskInspection.Absent, 5)]
    [InlineData(StartupTaskInspection.Unknown, 2)]
    [InlineData(StartupTaskInspection.Different, 2)]
    [InlineData(null, 2)]
    public void UnconfirmedRemoval_RequiresFreshAbsenceBeforeClearingWarning(StartupTaskInspection? task, int runStatus)
    {
        Assert.Null(SetupStartupPolicy.ReadUnpackagedRegistration(
            () => task ?? throw new COMException("Task Scheduler unavailable"), () => runStatus));
        Assert.False(SetupStartupPolicy.ReadUnpackagedRegistration(() => StartupTaskInspection.Absent, () => 2));
    }

    [Theory]
    [InlineData(StartupTaskInspection.Unknown, 2)]
    [InlineData(StartupTaskInspection.Different, 2)]
    [InlineData(StartupTaskInspection.Absent, 0)] // Value still present.
    [InlineData(StartupTaskInspection.Absent, 5)] // ERROR_ACCESS_DENIED is not not-found.
    [InlineData(null, 2)]
    public void SettingsDisable_UnconfirmedRemovalRefusesAfterShortcutCleanup(
        StartupTaskInspection? taskAfterDelete, int runValueStatus)
    {
        var shortcut = WriteShortcut();
        var deleteAttempted = false;
        var error = Assert.Throws<AutoStartRefusedException>(() =>
            AutoStartSettingsApplier.DisableUnpackaged(
                () => deleteAttempted = true,
                () => taskAfterDelete ?? throw new COMException("Task Scheduler unavailable"),
                () => runValueStatus, _startupDirectory, Name));

        Assert.False(error.IsDurable);
        if (runValueStatus != 0)
            Assert.Contains("could not confirm", error.Message);
        Assert.True(deleteAttempted);
        Assert.False(File.Exists(shortcut));
    }

    [Theory]
    [InlineData(true, 2)] // Missing Run value.
    [InlineData(false, 3)] // Missing Run key.
    public void SettingsDisable_RemovesTheTaskOrAcceptsConfirmedAbsence(bool initiallyPresent, int runValueStatus)
    {
        var shortcut = WriteShortcut();
        var present = initiallyPresent;
        var deleteAttempted = false;
        var inspectedAfterDelete = false;
        AutoStartSettingsApplier.DisableUnpackaged(
            () => { deleteAttempted = true; present = false; },
            () =>
            {
                inspectedAfterDelete = deleteAttempted;
                return present ? StartupTaskInspection.Different : StartupTaskInspection.Absent;
            },
            () => runValueStatus, _startupDirectory, Name);

        Assert.True(deleteAttempted);
        Assert.True(inspectedAfterDelete);
        Assert.False(present);
        Assert.False(File.Exists(shortcut));
    }

    [Fact]
    public void AutoStartManager_ReportsShortcutFailuresAndKeepsCleanupIndependent()
    {
        var source = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Services", "AutoStartManager.cs"));

        // The WinUI adapter must use strict inspection outside the catch that swallows failures.
        var settings = MethodBody(source, "private static void SetUnpackagedAutoStart(bool enable)");
        var beforeBestEffort = settings.ReplaceLineEndings("\n").Split("\n        try", 2)[0];
        Assert.Contains("WindowsStartupTaskRegistration.Unregister(taskName)", beforeBestEffort);
        Assert.Contains("InspectUnpackagedTask,", beforeBestEffort);
        Assert.Contains("WindowsStartupTaskRegistration.InspectStrict(AppIdentity.StartupTaskName, Environment.ProcessPath)", source);
        Assert.DoesNotContain("WindowsStartupTaskRegistration.Exists(", beforeBestEffort);

        // Display read-back must see a surviving shortcut.
        Assert.Contains("InstallerStartupShortcut.Exists(",
            MethodBody(source, "public static bool IsAutoStartEnabled()"));

        // Rollback uses the preference policy, never the conservative display value.
        var failed = MethodBody(source, "public static Task<bool> ResolveAutoStartAfterFailedChangeAsync(bool requested, Exception failure)");
        Assert.Contains("SetupStartupPolicy.ResolveUnpackagedAfterFailedChange(", failed);
        Assert.DoesNotContain("IsAutoStartEnabled", failed);
        Assert.Contains("SetupStartupPolicy.ReadUnpackagedRegistration(InspectUnpackagedTask, QueryUnpackagedRunValue)", source);
        Assert.DoesNotContain("WindowsStartupTaskRegistration.Exists(", source);
        Assert.DoesNotContain(".GetValue(", source);

        // Setup: Run-key and task cleanup must not depend on the shortcut removal.
        var setup = MethodBody(source, "public static Task ApplySetupPreferenceAsync(bool enable)");
        Assert.Contains("InstallerStartupShortcut.RemoveAfter(Apply,", setup);
        Assert.DoesNotContain("InstallerStartupShortcut.Remove(", setup);
    }

    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {signature}");
        var open = source.IndexOf('{', start);
        for (int i = open, depth = 0; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source[open..(i + 1)];
        }
        throw new InvalidOperationException($"Unbalanced {signature}");
    }

    private const string Name = "OpenClaw Companion";

    private void RemoveShortcut() => InstallerStartupShortcut.Remove(_startupDirectory, Name);

    private bool ShortcutExists() => InstallerStartupShortcut.Exists(_startupDirectory, Name);

    private string WriteShortcut()
    {
        var path = InstallerStartupShortcut.PathFor(_startupDirectory, Name);
        File.WriteAllText(path, "shortcut");
        return path;
    }
}
