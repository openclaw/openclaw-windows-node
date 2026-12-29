using Microsoft.Win32;
using OpenClaw.Shared;
using OpenClawTray.Helpers;
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel;

namespace OpenClawTray.Services;

/// <summary>
/// Manages Windows auto-start registration.
/// </summary>
public static class AutoStartManager
{
    private const string RegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private static readonly string AppName = AppIdentity.AutoStartRegistryName;
    // Deliberately no legacy-autostart cleanup here. The scheduled task named
    // AppIdentity.StartupTaskName is created by installer.iss and removed by the Inno
    // uninstaller, so deleting it from the packaged app would silently disable a legacy
    // install the user has not agreed to replace. Detecting a legacy install, obtaining
    // consent, and removing its registrations belong to a migration flow that asks first.

    /// <summary>
    /// Reports whether auto-start is currently enabled.
    /// </summary>
    /// <remarks>
    /// Display only, same caveat as <see cref="IsAutoStartEnabledAsync"/>: a packaged
    /// query that fails reads as false, so this value must never be persisted to
    /// <c>SettingsData.AutoStart</c>.
    /// </remarks>
    public static bool IsAutoStartEnabled()
    {
        if (AppIdentity.IsIsolated)
            return false;

        if (PackageHelper.IsPackaged)
            return IsPackagedAutoStartEnabled();

        return IsUnpackagedRegistrationPresent() is not false
            || InstallerStartupShortcut.Exists(StartupDirectory, AppIdentity.DisplayName);
    }

    // Unlike a name-only lookup, the strict executable check distinguishes our
    // enabled logon task from a disabled task that still needs removal.
    private static StartupTaskInspection InspectUnpackagedTask() =>
        WindowsStartupTaskRegistration.InspectStrict(AppIdentity.StartupTaskName, Environment.ProcessPath);

    private static bool? IsUnpackagedRegistrationPresent(AutoStartRefusedException? previous = null) =>
        SetupStartupPolicy.ReadUnpackagedRegistration(InspectUnpackagedTask, QueryUnpackagedRunValue, previous);

    // An Off preference alone does not tell a newly opened Settings page that
    // removal succeeded. Wait for any in-flight toggle before checking Windows.
    internal static Func<Task<bool>>? GetRemovalCheck(SemaphoreSlim mutationGate)
    {
        if (AppIdentity.IsIsolated || GatewayFixtureIsolation.IsEnabled || PackageHelper.IsPackaged)
            return null;

        return async () =>
        {
            await mutationGate.WaitAsync();
            try { return await IsAutoStartEnabledAsync(); }
            finally { mutationGate.Release(); }
        };
    }

    private static string StartupDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify);

    public static void SetAutoStart(bool enable)
    {
        ThrowIfFixtureMutation();
        EnsureRegistrationAllowed();
        if (PackageHelper.IsPackaged)
        {
            SetPackagedAutoStartAsync(enable).GetAwaiter().GetResult();
            return;
        }

        SetUnpackagedAutoStart(enable);
    }

    public static Task SetAutoStartAsync(bool enable)
    {
        ThrowIfFixtureMutation();
        EnsureRegistrationAllowed();
        return PackageHelper.IsPackaged
            ? SetPackagedAutoStartAsync(enable)
            : Task.Run(() => SetUnpackagedAutoStart(enable));
    }

    public static Task ApplySetupPreferenceAsync(bool enable)
    {
        ThrowIfFixtureMutation();
        EnsureRegistrationAllowed();
        if (PackageHelper.IsPackaged) return SetPackagedAutoStartAsync(enable);
        return Task.Run(() =>
        {
            var exe = Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
            if (enable && (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)))
                throw new InvalidOperationException("The OpenClaw executable is unavailable for Windows startup.");
            void Apply() => SetupStartupPolicy.ApplyUnpackaged(enable,
                () => WindowsStartupTaskRegistration.RegisterForSetup(exe, AppIdentity.StartupTaskName),
                () => WindowsStartupTaskRegistration.InspectStrict(AppIdentity.StartupTaskName, enable ? exe : null),
                () => WindowsStartupTaskRegistration.Unregister(AppIdentity.StartupTaskName),
                () =>
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RegistryKey, writable: true)
                        ?? throw new InvalidOperationException("The Windows startup registry key is unavailable.");
                    key.SetValue(AppName, WindowsStartupTaskRegistration.CreateBackgroundLaunchCommand(exe));
                },
                () =>
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, writable: true);
                    key?.DeleteValue(AppName, throwOnMissingValue: false);
                });
            if (enable) Apply();
            else InstallerStartupShortcut.RemoveAfter(Apply, StartupDirectory, AppIdentity.DisplayName);
        });
    }

    private static void EnsureRegistrationAllowed()
    {
        if (AppIdentity.IsIsolated)
            throw new AutoStartRefusedException("Windows startup registration is unavailable in an isolated app instance.");
    }

    /// <summary>
    /// Reports whether auto-start is currently enabled.
    /// </summary>
    /// <remarks>
    /// Suitable for display only. A packaged query that fails is reported as false, so
    /// this value must never be persisted to <c>SettingsData.AutoStart</c>: doing so
    /// turns a transient Windows failure into a permanent loss of the user's preference.
    /// Use <see cref="ReconcileAutoStartAsync"/> or
    /// <see cref="ResolveAutoStartAfterFailedChangeAsync"/> when the result will be stored.
    /// </remarks>
    public static Task<bool> IsAutoStartEnabledAsync() =>
        AppIdentity.IsIsolated
            ? Task.FromResult(false)
            : PackageHelper.IsPackaged
            ? IsPackagedAutoStartEnabledAsync()
            : Task.Run(IsAutoStartEnabled);

    /// <summary>
    /// Returns the auto-start value to persist after a change attempt threw, rolling the
    /// caller's optimistic write back only when Windows gives a definite answer.
    /// </summary>
    /// <remarks>
    /// See <see cref="AutoStartReconciliation.ResolveAfterFailedChangeAsync"/> for the
    /// policy. Unpackaged builds read the registry, scheduled task and installer Startup
    /// shortcut directly after a failed On. A failed Off stays Off when the logon task
    /// and Run key are gone, even if the installer shortcut survived, so a later save
    /// retries that shortcut and does not register a task. Only an enabled matching
    /// task or a surviving Run value restores On. A disabled or unverified task
    /// still prevents confirmation, but is not a reason to re-enable startup.
    /// </remarks>
    public static Task<bool> ResolveAutoStartAfterFailedChangeAsync(bool requested, Exception failure)
    {
        if (GatewayFixtureIsolation.IsEnabled)
            return Task.FromResult(false);

        if (AppIdentity.IsIsolated)
            return Task.FromResult(false);

        if (!PackageHelper.IsPackaged)
            return Task.Run(() =>
            {
                var enabled = SetupStartupPolicy.ResolveUnpackagedAfterFailedChange(
                    requested,
                    () => IsUnpackagedRegistrationPresent(failure as AutoStartRefusedException),
                    () => InstallerStartupShortcut.Exists(StartupDirectory, AppIdentity.DisplayName));
                if (!requested && enabled)
                    Logger.Warn($"Windows startup is still registered. Turn Start with Windows off again to retry removal: {failure.Message}");
                else if (!requested)
                    Logger.Warn($"Keeping auto-start off; the next settings save retries startup cleanup and the next launch retries the installer shortcut: {failure.Message}");
                return enabled;
            });

        return AutoStartReconciliation.ResolveAfterFailedChangeAsync(
            requested,
            failure,
            QueryPackagedAutoStartAsync);
    }

    /// <summary>
    /// Reconciles the persisted auto-start preference against the real Windows startup
    /// state and returns the value the app should now report and store.
    /// </summary>
    /// <remarks>
    /// Packaged builds need this at startup. The manifest installs the StartupTask
    /// disabled, and Windows (not the app) owns the state afterwards, so a preserved
    /// <c>AutoStart=true</c> setting carried over from an unpackaged install would
    /// otherwise be displayed as enabled while nothing actually launches at logon. The
    /// user can also flip the task in Settings &gt; Apps &gt; Startup at any time.
    ///
    /// Windows is treated as the source of truth: the stored intent is applied when it
    /// can be, and whatever Windows reports afterwards is what gets persisted.
    /// <see cref="AutoStartReconciliation.ReconcileAsync"/> owns the decision itself.
    /// Unpackaged builds instead keep a saved Off and remove a leftover installer Startup
    /// shortcut; see <see cref="SetupStartupPolicy.ReconcileUnpackaged"/>.
    /// </remarks>
    public static Task<bool> ReconcileAutoStartAsync(bool configured)
    {
        ThrowIfFixtureMutation();
        if (AppIdentity.IsIsolated)
            return Task.FromResult(false);

        if (!PackageHelper.IsPackaged)
            return Task.Run(() => SetupStartupPolicy.ReconcileUnpackaged(
                configured,
                () => InstallerStartupShortcut.Remove(StartupDirectory, AppIdentity.DisplayName),
                ex => Logger.Warn(
                    $"Could not remove the installer startup shortcut; keeping auto-start off and retrying at next launch: {ex.Message}")));

        return AutoStartReconciliation.ReconcileAsync(
            configured,
            QueryPackagedAutoStartAsync,
            SetPackagedAutoStartAsync);
    }

    private static void ThrowIfFixtureMutation()
    {
        try
        {
            AutoStartReconciliation.ThrowIfFixtureMutation();
        }
        catch (AutoStartRefusedException ex)
        {
            Logger.Warn(ex.Message);
            throw;
        }
    }

    private static void SetUnpackagedAutoStart(bool enable)
    {
        // Outside the legacy best-effort catch so fixture refusals cannot look successful.
        ThrowIfFixtureMutation();

        if (!enable)
        {
            DeleteRunKey();
            var taskName = AppIdentity.StartupTaskName;
            AutoStartSettingsApplier.DisableUnpackaged(
                () => WindowsStartupTaskRegistration.Unregister(taskName),
                InspectUnpackagedTask,
                QueryUnpackagedRunValue, StartupDirectory, AppIdentity.DisplayName);
            Logger.Info("Auto-start disabled");
            return;
        }

        try
        {
            var exePath = Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
            if (WindowsStartupTaskRegistration.Register(exePath, AppIdentity.StartupTaskName))
            {
                DeleteRunKey();
                Logger.Info("Auto-start enabled via scheduled task");
                return;
            }

            using var key = Registry.CurrentUser.CreateSubKey(RegistryKey, true);
            if (key == null)
            {
                Logger.Warn($"Auto-start registry key unavailable: HKCU\\{RegistryKey}");
                return;
            }

            key.SetValue(AppName, WindowsStartupTaskRegistration.CreateBackgroundLaunchCommand(exePath));
            Logger.Info("Auto-start enabled");
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to set auto-start: {ex.Message}");
        }
    }

    private static bool IsPackagedAutoStartEnabled()
    {
        try
        {
            var startupTask = StartupTask.GetAsync(AppIdentity.PackageStartupTaskId)
                .AsTask()
                .GetAwaiter()
                .GetResult();
            return startupTask.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to query packaged auto-start: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> IsPackagedAutoStartEnabledAsync() =>
        await QueryPackagedAutoStartAsync() == AutoStartState.Enabled;

    private static async Task<AutoStartState> QueryPackagedAutoStartAsync()
    {
        try
        {
            var startupTask = await StartupTask.GetAsync(AppIdentity.PackageStartupTaskId);
            return startupTask.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy
                ? AutoStartState.Enabled
                : AutoStartState.Disabled;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to query packaged auto-start: {ex.Message}");
            return AutoStartState.Unknown;
        }
    }

    private static async Task SetPackagedAutoStartAsync(bool enable)
    {
        ThrowIfFixtureMutation();

        var startupTask = await StartupTask.GetAsync(AppIdentity.PackageStartupTaskId);
        if (!enable)
        {
            startupTask.Disable();
            Logger.Info("Packaged auto-start disabled");
            return;
        }

        if (startupTask.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy)
        {
            Logger.Info("Packaged auto-start already enabled");
            return;
        }

        var state = await startupTask.RequestEnableAsync();
        if (state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy)
        {
            Logger.Info("Packaged auto-start enabled");
            return;
        }

        throw new AutoStartRefusedException(
            state switch
            {
                StartupTaskState.DisabledByUser =>
                    "Windows startup is disabled by the user. Re-enable OpenClaw Companion in Settings > Apps > Startup.",
                StartupTaskState.DisabledByPolicy =>
                    "Windows startup is disabled by policy.",
                _ => $"Windows did not enable the packaged startup task (state: {state})."
            },
            state is StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy);
    }

    private static int QueryUnpackagedRunValue()
    {
        // GetValue can return null on query errors. Ask for the status without reading value data.
        const uint rrfRtAny = 0x0000ffff, rrfNoExpand = 0x10000000;
        return RegGetValueW((nint)(int)RegistryHive.CurrentUser, RegistryKey, AppName,
            rrfRtAny | rrfNoExpand, 0, 0, 0);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegGetValueW(nint hkey, string subKey, string value, uint flags,
        nint type, nint data, nint dataSize);

    private static void DeleteRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, writable: true);
            key?.DeleteValue(AppName, false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to remove auto-start registry key: {ex.Message}");
        }
    }
}
