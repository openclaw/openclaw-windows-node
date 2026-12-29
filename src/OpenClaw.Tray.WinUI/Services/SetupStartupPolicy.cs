using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using OpenClaw.Shared;

namespace OpenClawTray.Services;

internal static class SetupStartupPolicy
{
    public static void ApplyUnpackaged(bool enabled, Func<StartupTaskRegistrationOutcome> registerTask,
        Func<StartupTaskInspection> inspectTask,
        Func<bool> unregisterTask, Action writeRunKey, Action deleteRunKey)
    {
        if (enabled)
        {
            var result = registerTask();
            if (result == StartupTaskRegistrationOutcome.Registered) { deleteRunKey(); return; }
            var actual = inspectTask();
            if (actual == StartupTaskInspection.ExpectedEnabled) { deleteRunKey(); return; }
            if (result == StartupTaskRegistrationOutcome.Rejected && actual == StartupTaskInspection.Absent)
                writeRunKey();
            else
                throw new InvalidOperationException("Windows startup registration could not be confirmed. Retry; no fallback entry was created.");
            return;
        }
        deleteRunKey();
        var state = inspectTask();
        if (state == StartupTaskInspection.Unknown)
            throw new InvalidOperationException("The Windows startup task state is unavailable. Retry the startup preference.");
        if (state != StartupTaskInspection.Absent && !unregisterTask())
            throw new InvalidOperationException("Windows did not remove the startup task. Retry the startup preference.");
    }

    // A saved Off must not leave the installer shortcut in place. If removal fails, Off is
    // kept: reporting On would be persisted and register a logon task or Run key, and later
    // launches would stop retrying the removal.
    public static bool ReconcileUnpackaged(bool configured, Action removeLeftover, Action<Exception> reportRemovalFailure)
    {
        if (configured)
            return true;

        try
        {
            removeLeftover();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reportRemovalFailure(ex);
        }

        return false;
    }

    // A delete can finish before rollback. Prefer each fresh result independently:
    // a failed Run query cannot resurrect a task Windows now confirms is gone.
    internal static bool? ReadUnpackagedRegistration(Func<StartupTaskInspection> inspectTask,
        Func<int> queryRunValue, AutoStartRefusedException? previous = null)
    {
        var runValue = RunValueRegistration(queryRunValue());
        if (runValue == true || (runValue is null && previous?.RunValueConfirmed == true))
            return true;

        StartupTaskInspection task;
        try
        {
            task = inspectTask();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to inspect the Windows startup task: {ex.Message}");
            task = StartupTaskInspection.Unknown;
        }

        if (task == StartupTaskInspection.Unknown && previous?.TaskConfirmed == true)
            return true;
        return TaskRegistration(task) switch
        {
            true => true,
            false => runValue,
            null => null,
        };
    }

    // Only a confirmed enabled task or a surviving Run value may turn Off back to On.
    // A disabled or mismatched task blocks successful removal but must not cause
    // the next unrelated settings save to register startup.
    // A failed Off stays Off when the logon task and Run value are gone, even if the
    // installer shortcut survived. Storing On in that case would register a task on
    // the next settings save and stop launch reconciliation from retrying the shortcut.
    // When Windows cannot answer, the request stands: only a definite answer may
    // overwrite the user's intent, so the next save retries removal instead of
    // registering startup again.
    public static bool ResolveUnpackagedAfterFailedChange(bool requested, Func<bool?> registrationExists,
        Func<bool> shortcutExists)
    {
        return registrationExists() switch
        {
            true => true,
            null => requested,
            false => requested && shortcutExists(),
        };
    }

    /// <summary>
    /// Only an exact enabled task proves startup. Different includes disabled tasks;
    /// it proves neither that the app will launch nor that the task was removed.
    /// </summary>
    public static bool? TaskRegistration(StartupTaskInspection? inspection) => inspection switch
    {
        StartupTaskInspection.Absent => false,
        StartupTaskInspection.ExpectedEnabled => true,
        _ => null,
    };

    /// <summary>
    /// Reads a RegGetValueW status for the Run value: success is present, file or path
    /// not found is absent, and any other error (for example access denied) is no answer.
    /// </summary>
    public static bool? RunValueRegistration(int queryStatus) => queryStatus switch
    {
        0 => true,
        ErrorFileNotFound or ErrorPathNotFound => false,
        _ => null,
    };

    private const int ErrorFileNotFound = 2, ErrorPathNotFound = 3;

    public static async Task ApplyClassicPreferenceAsync(bool? preference, Func<bool, Task> apply, Func<Task> warn)
    {
        if (preference is not { } enabled) return;
        try { await apply(enabled); }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or
            SecurityException or Win32Exception or COMException or NotSupportedException)
        {
            await warn();
        }
    }
}
