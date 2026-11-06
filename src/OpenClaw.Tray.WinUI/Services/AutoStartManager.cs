using Microsoft.Win32;
using OpenClaw.Shared;
using OpenClawTray.Helpers;
using System;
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

        return IsUnpackagedRegistrationPresent()
            || InstallerStartupShortcut.Exists(StartupDirectory, AppIdentity.DisplayName);
    }

    private static bool IsUnpackagedRegistrationPresent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, false);
            if (key?.GetValue(AppName) != null)
                return true;
        }
        catch
        {
        }

        return WindowsStartupTaskRegistration.Exists(AppIdentity.StartupTaskName);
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
    /// shortcut directly after a failed On. A failed Off keeps Off even when the shortcut,
    /// Run key or task survived, so a later settings save cannot register a logon task;
    /// later saves retry the removal and launch reconciliation retries the shortcut.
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
                    IsUnpackagedRegistrationPresent,
                    () => InstallerStartupShortcut.Exists(StartupDirectory, AppIdentity.DisplayName));
                if (!requested)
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

        AutoStartRefusedException? refusal = null;
        try
        {
            if (enable)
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
            else
            {
                DeleteRunKey();
                var taskName = AppIdentity.StartupTaskName;
                if (WindowsStartupTaskRegistration.Exists(taskName))
                    WindowsStartupTaskRegistration.Unregister(taskName);
                if (UnpackagedRunValueRemains() || WindowsStartupTaskRegistration.Exists(taskName))
                {
                    refusal = new AutoStartRefusedException(
                        "Windows did not remove the startup Run value or the logon task. Retry the startup preference.");
                }
                else
                {
                    Logger.Info("Auto-start disabled");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to set auto-start: {ex.Message}");
        }

        // Outside the best-effort catch: a shortcut that remains still launches the app, so
        // the failure reaches the caller, which keeps Off; later saves and launches retry it.
        // A task or Run value that remains is reported after that removal, so one failure
        // does not skip the other.
        if (!enable)
            InstallerStartupShortcut.Remove(StartupDirectory, AppIdentity.DisplayName);
        if (refusal is not null)
            throw refusal;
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

    private static bool UnpackagedRunValueRemains()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, writable: false);
            return key?.GetValue(AppName) != null;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to read the auto-start Run value: {ex.Message}");
            return true;
        }
    }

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
