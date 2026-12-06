using OpenClaw.Connection;
using OpenClaw.SetupEngine;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
using OpenClaw.Shared;

namespace OpenClawTray;

/// <summary>
/// Headless CLI handler for the --headless-setup flag. Attaches to the parent console
/// and runs the WSL SetupEngine pipeline with an optional config file, skipping setup
/// when the data directory is already configured unless --force-setup is passed.
/// </summary>
/// <remarks>
/// The interactive setup window asks the user to confirm before replacing state. This handler
/// applies the same gate for an app-owned distro, its data, and the local gateway record: it
/// refuses unless --replace-existing is passed. A distro or distro data not proven to be
/// app-owned is never replaced headlessly, even with --replace-existing. The refusal directs the
/// user to interactive setup or manual removal. The distro and local data dir come from the app
/// identity and are shared across OPENCLAW_TRAY_DATA_DIR profiles. Without --replace-existing
/// the engine receives --preserve-existing: it re-checks admission while holding SetupRunLock's
/// shared-target lock, and CleanupStaleDistroStep refuses to remove any distro. The whole run
/// holds the tray's single-instance mutex for this profile, and the engine also opens the shared
/// setup-target lock exclusively, so a tray holding a <see cref="SetupTargetLease"/> in any
/// profile cannot have the shared WSL distro replaced underneath it.
/// </remarks>
internal static class CliSetupHandler
{
    // Held until process exit, like App._innoMigrationLease, so a concurrent Store
    // migration sees this install as active for the whole setup run.
    private static IDisposable? s_migrationLease;

    // Held until process exit so normal startup cannot overlap the pipeline. A tray that
    // started first makes TryAcquire fail; a tray started during setup sees this owner.
    private static Mutex? s_instanceLock;

    public static async Task RunAsync(string[] args)
    {
        ParentConsole.Attach();
        try
        {
            var request = TryAdmit(args, out var exitCode);
            if (request is null)
            {
                Environment.Exit(exitCode);
                return;
            }

            // The pipeline stays off the WinUI dispatcher: ExistingConfigDetector.Detect and
            // other setup helpers block on async work, which deadlocks under the UI
            // synchronization context.
            Environment.Exit(await Task.Run(() => RunCoreAsync(request)));
        }
        catch (Exception ex)
        {
            // Every path must exit. An escaped exception would leave a windowless
            // WinUI process that never terminates.
            Console.Error.WriteLine($"ERROR: Headless setup failed: {ex.Message}");
            Environment.Exit(1);
        }
    }

    /// <summary>
    /// Parses the command line and takes everything that must outlive the pipeline. A Windows
    /// mutex belongs to the thread that takes it, so admission runs on the entry thread and keeps
    /// the handle for the process lifetime instead of a thread-pool thread that may retire.
    /// </summary>
    private static CliSetupRequest? TryAdmit(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (!CliSetupCommandLine.TryParse(args, out var request, out var error))
        {
            exitCode = Fail(2, error!);
            return null;
        }

        if (PackageHelper.IsPackaged)
        {
            exitCode = Fail(2, "Headless setup is not available in the packaged (MSIX) app. Run setup from the app instead.");
            return null;
        }

        switch (TrayInstanceLock.TryAcquire(
                    Environment.GetEnvironmentVariable("OPENCLAW_TRAY_DATA_DIR"),
                    out s_instanceLock,
                    out var instanceLockError))
        {
            case TrayInstanceLockResult.AlreadyInUse:
                exitCode = Fail(2, "OpenClaw is running for this data directory. Quit it before running headless setup.");
                return null;
            case TrayInstanceLockResult.Unavailable:
                exitCode = Fail(2, $"Headless setup could not take the OpenClaw single-instance lock: {instanceLockError}");
                return null;
        }

        // A completed Store migration retires this unpackaged install; setup must not recreate its
        // gateway. The guidance that normal startup shows in a dialog goes to stderr here.
        if (InnoMigrationStartupGuard.TryGetStopGuidance(out s_migrationLease, out var migrationGuidanceKey))
        {
            exitCode = Fail(2, LocalizationHelper.GetString(migrationGuidanceKey));
            return null;
        }

        return request;
    }

    private static async Task<int> RunCoreAsync(CliSetupRequest request)
    {
        var dataDir = AppIdentity.ResolveRoamingDataDirectory();
        var localDataDir = AppIdentity.ResolveSetupLocalDataDirectory();
        if (!request.Force)
        {
            bool requiresSetup;
            try
            {
                var registry = new GatewayRegistry(dataDir);
                registry.Load();
                // Same predicate the tray uses to auto-open setup, so "skipped" means
                // the launched tray will not prompt for setup either.
                requiresSetup = StartupSetupState.RequiresSetup(new SettingsManager(dataDir), dataDir, registry);
            }
            catch (DeviceIdentityLoadException ex)
            {
                return Fail(1,
                    $"The saved gateway identity in '{dataDir}' could not be read: {ex.Message} " +
                    $"Pass {CliSetupCommandLine.ForceFlag} to replace it.");
            }

            if (!requiresSetup)
            {
                Console.WriteLine(
                    $"Headless setup skipped: '{dataDir}' is already configured. " +
                    $"Pass {CliSetupCommandLine.ForceFlag} to run setup again.");
                return 0;
            }
        }

        var existing = ExistingConfigDetector.Detect(dataDir, AppIdentity.SetupDistroName, localDataDir);
        var refusal = CliSetupCommandLine.GetReplacementRefusal(
            request,
            hasExistingState: existing.HasLocalGateway || existing.HasDistro || existing.HasDistroDataDirectory,
            ownershipUnproven: ExistingConfigDetector.RequiresDestructiveConfirmation(existing),
            hasDistro: existing.HasDistro,
            distroName: AppIdentity.SetupDistroName,
            distroDataDirectory: Path.Combine(localDataDir, "wsl", AppIdentity.SetupDistroName),
            replacementSummary: ExistingConfigDetector.BuildReplacementSummary(existing));
        if (refusal is not null)
            return Fail(2, refusal);

        var setupArgs = CliSetupCommandLine.BuildEngineArguments(
            request,
            dataDir,
            localDataDir,
            AppIdentity.SetupDistroName,
            AppIdentity.SetupGatewayPort);

        Console.WriteLine("OpenClaw Setup: running SetupEngine (headless)");
        Console.WriteLine($"  Arguments:  {string.Join(' ', setupArgs)}");
        Console.WriteLine();

        return await OpenClaw.SetupEngine.Program.Main(setupArgs);
    }

    private static int Fail(int exitCode, string message)
    {
        Console.Error.WriteLine($"ERROR: {message}");
        return exitCode;
    }
}
