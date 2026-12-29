using OpenClaw.Shared;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Services;

internal static class AutoStartSettingsApplier
{
    // The caller holds the Windows mutation gate, but other settings writers
    // can commit while Windows is applying the toggle.
    internal static async Task<bool> ApplyToggleAsync(bool requested, Func<bool> readPreference,
        Action<bool> persist, Func<bool, Task> apply, Func<Exception, Task<bool>> resolveFailure)
    {
        var previous = readPreference();
        var persisted = false;
        try
        {
            persist(requested);
            persisted = true;
            await apply(requested);
            return readPreference() == requested;
        }
        catch (Exception ex)
        {
            Logger.Error($"ApplyAutoStart failed: {ex.Message}");
            var recovered = await resolveFailure(ex);
            // Only write a real correction. In particular, unpackaged removal
            // keeps the committed Off and must not replay it over a newer On.
            var current = readPreference();
            var shouldPersist = persisted
                ? AutoStartReconciliation.ShouldPersistReconciledValue(requested, current, recovered)
                : current == previous;
            if (!shouldPersist)
                return false;

            try { persist(recovered); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SettingsPersistenceConflictException)
            {
                Logger.Error($"Could not save the recovered startup preference: {error.Message}");
            }
            return false;
        }
    }

    internal static void DisableUnpackaged(Action unregisterTask, Func<StartupTaskInspection> inspectTask,
        Func<int> queryRunValue, string startupDirectory, string displayName)
    {
        void RemoveRegistration()
        {
            unregisterTask();
            var registration = SetupStartupPolicy.ReadUnpackagedRegistration(inspectTask, queryRunValue);
            if (registration is not false)
                throw new AutoStartRefusedException(registration == true
                    ? "The startup Run value or logon task is still registered. Retry removal."
                    : "Windows could not confirm removal of the startup Run value and logon task. Retry removal.");
        }

        InstallerStartupShortcut.RemoveAfter(RemoveRegistration, startupDirectory, displayName);
    }

    // Retry is not a new preference. Recheck Off after waiting for the gate
    // and after the OS write, without saving or triggering a settings refresh.
    internal static async Task<bool> RetryRemovalAsync(SemaphoreSlim mutationGate,
        Func<bool> readPreference, Func<bool, Task> apply)
    {
        try
        {
            await ApplyExplicitAsync(mutationGate, false, readPreference, apply, CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Startup removal retry did not complete: {ex.Message}");
            return false;
        }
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
