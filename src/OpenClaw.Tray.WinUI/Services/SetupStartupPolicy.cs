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

    // A failed Off stays Off when the logon task and Run key are gone, even if the
    // installer shortcut survived. Storing On in that case would register a task on
    // the next settings save and stop launch reconciliation from retrying the shortcut.
    // A task or Run key that is still present is On: Settings must not show Off while
    // Windows still starts the app. Turning the toggle off again retries removal.
    public static bool ResolveUnpackagedAfterFailedChange(bool requested, Func<bool> registrationExists,
        Func<bool> shortcutExists)
    {
        if (registrationExists())
            return true;
        return requested && shortcutExists();
    }

    /// <summary>
    /// A task query counts as still registered unless it confirms the task is gone.
    /// Unknown and a failed query are not absence: storing Off would hide a logon task.
    /// </summary>
    public static bool TaskQueryStillRegistered(StartupTaskInspection? inspection) =>
        inspection is not StartupTaskInspection.Absent;

    /// <summary>
    /// A Run-value query counts as still registered unless Windows reports the value or
    /// key not found. Access denied and other errors are not absence.
    /// </summary>
    public static bool RunValueStillRegistered(int queryStatus) =>
        queryStatus is not (ErrorFileNotFound or ErrorPathNotFound);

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
