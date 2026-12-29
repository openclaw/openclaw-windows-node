using OpenClaw.Shared;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Services;

internal static class AutoStartSettingsApplier
{
    internal static void DisableUnpackaged(Action unregisterTask, Func<StartupTaskInspection> inspectTask,
        Func<int> queryRunValue, string startupDirectory, string displayName)
    {
        void RemoveRegistration()
        {
            unregisterTask();
            var taskConfirmed = false;
            var runValueConfirmed = false;
            try
            {
                var task = SetupStartupPolicy.TaskRegistration(inspectTask());
                taskConfirmed = task == true;
                if (!taskConfirmed)
                {
                    var status = queryRunValue();
                    var runValue = SetupStartupPolicy.RunValueRegistration(status);
                    if (task == false && runValue == false)
                        return;
                    runValueConfirmed = runValue == true;
                    if (runValue is null)
                        Logger.Warn($"Failed to query the auto-start Run value: Windows error {status}.");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to inspect Windows auto-start registration: {ex.Message}");
            }

            throw new AutoStartRefusedException(
                "Windows could not confirm removal of the startup Run value and logon task. Retry the startup preference.")
            {
                TaskConfirmed = taskConfirmed,
                RunValueConfirmed = runValueConfirmed,
            };
        }

        InstallerStartupShortcut.RemoveAfter(RemoveRegistration, startupDirectory, displayName);
    }

    internal static async Task ApplyExplicitAsync(SemaphoreSlim mutationGate, bool requested,
        Func<bool> readPreference, Func<bool, Task> apply, CancellationToken ct)
    {
        await mutationGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (readPreference() != requested)
                throw new InvalidOperationException("The startup preference changed. Review it before continuing.");
            await apply(requested);
            ct.ThrowIfCancellationRequested();
            if (readPreference() != requested)
                throw new InvalidOperationException("The startup preference changed while Windows was applying it.");
        }
        finally { mutationGate.Release(); }
    }

    internal static async Task ApplyLatestAsync(
        SemaphoreSlim mutationGate,
        Func<bool> readPreference,
        Func<bool, Task> setEnabledAsync)
    {
        // Every preference save schedules this background refresh. Fixture-local
        // preferences may be saved without touching Windows; explicit auto-start
        // toggles still go through AutoStartManager and visibly refuse mutation.
        // Validate before waiting or reading so malformed fixture contexts fail closed.
        if (GatewayFixtureIsolation.IsEnabled)
            return;

        await mutationGate.WaitAsync();
        try
        {
            // A queued settings-save effect must read after any toggle or reconciliation finishes.
            await setEnabledAsync(readPreference());
        }
        finally
        {
            mutationGate.Release();
        }
    }
}
