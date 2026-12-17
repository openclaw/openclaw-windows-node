using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using OpenClaw.Connection;
using OpenClaw.Shared;

namespace OpenClaw.SetupEngine;

// ═══════════════════════════════════════════════════════════════════
// WSL STEPS
// ═══════════════════════════════════════════════════════════════════

public sealed class CreateWslInstanceStep : SetupStep
{
    private static readonly TimeSpan DistroVersionVerificationTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan[] FreshDistroProbeTimeouts =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(90),
    ];

    private readonly record struct FreshDistroVerification(StepResult Result, bool PreserveRegistration);

    private enum FreshDistroListOutcome
    {
        Registered,
        CompletedWithoutDistro,
        ListDidNotComplete,
    }

    private readonly IWslRegistrationInspector _registrationInspector;
    private readonly Func<ICommandRunner, string, string, CancellationToken, Task<bool>> _registerCleanup;
    private bool _createdRegistrationThisAttempt;
    private bool _preserveRegistrationOnRollback;

    public override string Id => "wsl-create";
    public override string DisplayName => "Create WSL instance";
    public override bool CanRetry => false;

    public CreateWslInstanceStep()
        : this(new WindowsWslRegistrationInspector(),
            (commands, distro, installPath, ct) =>
                GatewayPackageCleanup.RegisterAsync(commands, distro, installPath, ct: ct))
    {
    }

    internal CreateWslInstanceStep(
        IWslRegistrationInspector registrationInspector,
        Func<ICommandRunner, string, string, CancellationToken, Task<bool>>? registerCleanup = null)
    {
        _registrationInspector = registrationInspector ?? throw new ArgumentNullException(nameof(registrationInspector));
        _registerCleanup = registerCleanup ?? ((commands, distro, installPath, ct) =>
            GatewayPackageCleanup.RegisterAsync(commands, distro, installPath, ct: ct));
    }

    public override async Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct)
    {
        _preserveRegistrationOnRollback = false;
        _createdRegistrationThisAttempt = false;
        var distro = ctx.DistroName!;
        var baseDistro = ctx.Config.BaseDistro.Trim();

        if (string.IsNullOrWhiteSpace(baseDistro))
            return StepResult.Terminal("BaseDistro is required for fresh WSL gateway setup.");

        if (!DistroInstallPathPolicy.TryGetNewInstallPath(ctx.LocalDataDir, distro, out var installPath, out var pathError))
            return StepResult.Terminal(pathError);

        ctx.Logger.Info($"Creating clean app-owned WSL distro '{distro}' from '{baseDistro}' at '{installPath}'");

        var existing = await ctx.Commands.RunAsyncAllowingInheritedPipeHandleEscape(
            WslConstants.WslExePath,
            ["--list", "--quiet"],
            TimeSpan.FromSeconds(15),
            ct: ct);
        if (existing.ExitCode != 0)
            return StepResult.Fail($"Failed to list WSL distros before creating '{distro}': {existing.Stderr}");

        if (WslInstallSupport.ContainsDistro(existing.Stdout, distro))
            return StepResult.Fail($"Target WSL distro '{distro}' still exists after cleanup; refusing to create a new gateway over unknown state.");

        var pathCheck = EnsureInstallPathReady(ctx, distro, installPath);
        if (!pathCheck.IsSuccess)
            return pathCheck;

        try
        {
            await ManagedDistroOwnership.WriteMarkerAsync(
                ctx.LocalDataDir,
                distro,
                installPath,
                ct);
        }
        catch (Exception ex) when (
            ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            return StepResult.Fail(
                $"OpenClaw could not record ownership before creating WSL distro '{distro}': {ex.Message}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(installPath)!);

        _createdRegistrationThisAttempt = true;
        var installArgs = WslInstallSupport.BuildDirectInstallArgs(baseDistro, distro, installPath);
        ctx.Logger.Info($"Installing fresh WSL distro with arguments: {string.Join(' ', installArgs)}");
        var install = await ctx.Commands.RunAsync(
            WslConstants.WslExePath,
            installArgs,
            TimeSpan.FromMinutes(15),
            ct: ct);

        if (install.ExitCode != 0)
        {
            var cleanupError = await CleanupPartialInstall(ctx, distro, installPath, ct);
            return StepResult.Fail(
                $"Fresh WSL install failed for '{distro}' from '{baseDistro}' (exit {install.ExitCode}): {FirstNonEmpty(install.Stderr, install.Stdout)}{cleanupError}");
        }

        if (!await _registerCleanup(ctx.Commands, distro, installPath, ct))
        {
            ctx.Logger.Warn(GatewayPackageCleanup.CleanupUnavailableWarning);
            ctx.ShowGatewayCleanupUnavailableWarning?.Invoke();
        }

        var verify = await VerifyFreshDistro(ctx, distro, installPath, ct);
        if (!verify.Result.IsSuccess)
        {
            _preserveRegistrationOnRollback = verify.PreserveRegistration;
            var cleanupError = await CleanupPartialInstall(
                ctx,
                distro,
                installPath,
                ct,
                verify.PreserveRegistration);
            return StepResult.Fail($"{verify.Result.Message}{cleanupError}");
        }

        return verify.Result;
    }

    private static StepResult EnsureInstallPathReady(SetupContext ctx, string distro, string installPath)
    {
        if (File.Exists(installPath))
        {
            if (File.GetAttributes(installPath).HasFlag(FileAttributes.ReparsePoint))
                return StepResult.Fail($"App-owned WSL install path '{installPath}' is a reparse point; remove it manually and retry setup.");

            // The distro cleanup step only inspects directories, so a plain file at the managed
            // install path carries no ownership proof. PreserveExisting wins over destructive
            // consent, so a caller that asked setup to leave existing state alone keeps the file
            // even when consent was also supplied.
            if (ctx.Config.PreserveExisting)
                return BuildUnownedInstallPathFailure(ctx, installPath);

            // Removing unproven state needs the same explicit consent as unregistering an
            // unowned distro or deleting an unowned data directory.
            if (!CleanupStaleDistroStep.HasExplicitDestructiveConsent(ctx, distro))
                return BuildUnownedInstallPathFailure(ctx, installPath);

            ctx.Logger.Info($"Removing non-directory entry at app-managed WSL install path: {installPath}");
            File.Delete(installPath);
            return StepResult.Ok();
        }

        if (!Directory.Exists(installPath))
            return StepResult.Ok();

        if (new DirectoryInfo(installPath).Attributes.HasFlag(FileAttributes.ReparsePoint))
            return StepResult.Fail($"App-owned WSL install directory '{installPath}' is a reparse point; remove it manually and retry setup.");

        if (Directory.EnumerateFileSystemEntries(installPath).Any())
        {
            return StepResult.Fail(
                $"App-owned WSL install directory '{installPath}' still contains files after cleanup; refusing to create a new gateway over unknown state.");
        }

        Directory.Delete(installPath);
        return StepResult.Ok();
    }

    private static StepResult BuildUnownedInstallPathFailure(SetupContext ctx, string installPath)
    {
        ctx.Logger.Decision(
            $"File at app-managed WSL install path '{installPath}' is not proven OpenClaw-owned",
            "preserve existing data");
        var recovery = ctx.Config.Headless
            ? "Move or remove it, then rerun headless setup."
            : "Remove it manually, or return to the start of OpenClaw setup and confirm its permanent replacement.";
        return StepResult.Terminal(
            $"A file that OpenClaw does not own occupies the app-managed WSL install path '{installPath}' and was preserved. {recovery}");
    }

    private static async Task<FreshDistroVerification> VerifyFreshDistro(SetupContext ctx, string distro, string installPath, CancellationToken ct)
    {
        // wsl.exe can stall on --list right after --install while the service finishes
        // registering the new distro, so retry with escalating timeouts like the root probe.
        // A timed-out or failed list is not proof the new distro is absent.
        var registration = await ProbeFreshDistroRegistrationAsync(ctx, distro, ct);
        if (registration != FreshDistroListOutcome.Registered)
        {
            var environmentIssue = await PreflightWslStep.DetectEnvironmentIssueAsync(ctx, ct);
            var listNeverCompleted = registration == FreshDistroListOutcome.ListDidNotComplete;
            var baseMessage = listNeverCompleted
                ? $"Fresh WSL install could not list distros after installing '{distro}'."
                : $"Fresh WSL install did not register expected distro '{distro}'.";
            return new FreshDistroVerification(
                StepResult.Fail(environmentIssue != null ? $"{baseMessage} {environmentIssue}" : baseMessage),
                PreserveRegistration: listNeverCompleted);
        }

        var verbose = await ctx.Commands.RunAsyncAllowingInheritedPipeHandleEscape(
            WslConstants.WslExePath,
            ["--list", "--verbose"],
            DistroVersionVerificationTimeout,
            ct: ct);
        if (verbose.ExitCode != 0 || !WslInstallSupport.TryGetDistroVersion(verbose.Stdout, distro, out var version))
            return new FreshDistroVerification(
                StepResult.Fail($"Fresh WSL install registered '{distro}', but setup could not verify it is WSL2."),
                PreserveRegistration: false);

        if (version != 2)
            return new FreshDistroVerification(
                StepResult.Fail($"Fresh WSL install registered '{distro}' as WSL{version}; WSL2 is required."),
                PreserveRegistration: false);

        CommandResult? probe = null;
        for (var attempt = 0; attempt < FreshDistroProbeTimeouts.Length; attempt++)
        {
            probe = await ctx.Commands.RunAsync(
                WslConstants.WslExePath,
                ["-d", distro, "-u", "root", "--", "sh", "-lc", "id -u && test -d / && echo OPENCLAW_FRESH_WSL_READY"],
                FreshDistroProbeTimeouts[attempt],
                ct: ct);
            if (probe.ExitCode == 0
                && probe.Stdout.Contains("OPENCLAW_FRESH_WSL_READY", StringComparison.Ordinal))
            {
                break;
            }

            if (attempt < FreshDistroProbeTimeouts.Length - 1)
            {
                ctx.Logger.Warn(
                    $"Fresh WSL distro '{distro}' root probe was not ready " +
                    $"(attempt {attempt + 1}/{FreshDistroProbeTimeouts.Length}); retrying.");
            }
        }

        if (probe is null
            || probe.ExitCode != 0
            || !probe.Stdout.Contains("OPENCLAW_FRESH_WSL_READY", StringComparison.Ordinal))
        {
            var detail = probe is null ? "no output" : FirstNonEmpty(probe.Stderr, probe.Stdout);
            return new FreshDistroVerification(
                StepResult.Fail($"Fresh WSL distro '{distro}' could not run a root verification command: {detail}"),
                PreserveRegistration: false);
        }

        return new FreshDistroVerification(
            StepResult.Ok($"Created clean WSL2 distro '{distro}' at '{installPath}'"),
            PreserveRegistration: false);
    }

    private static async Task<FreshDistroListOutcome> ProbeFreshDistroRegistrationAsync(
        SetupContext ctx,
        string distro,
        CancellationToken ct)
    {
        var lastListCompletedWithoutDistro = false;
        for (var attempt = 0; attempt < FreshDistroProbeTimeouts.Length; attempt++)
        {
            var list = await ctx.Commands.RunAsyncAllowingInheritedPipeHandleEscape(
                WslConstants.WslExePath,
                ["--list", "--quiet"],
                FreshDistroProbeTimeouts[attempt],
                ct: ct);
            var listCompleted = list.ExitCode == 0 && !list.TimedOut;
            if (listCompleted && WslInstallSupport.ContainsDistro(list.Stdout, distro))
                return FreshDistroListOutcome.Registered;

            lastListCompletedWithoutDistro = listCompleted;

            if (attempt < FreshDistroProbeTimeouts.Length - 1)
            {
                ctx.Logger.Warn(
                    $"Fresh WSL distro '{distro}' was not listed yet (exit={list.ExitCode}, " +
                    $"attempt {attempt + 1}/{FreshDistroProbeTimeouts.Length}); retrying.");
            }
        }

        return lastListCompletedWithoutDistro
            ? FreshDistroListOutcome.CompletedWithoutDistro
            : FreshDistroListOutcome.ListDidNotComplete;
    }

    private async Task<string> CleanupPartialInstall(
        SetupContext ctx,
        string distro,
        string installPath,
        CancellationToken ct,
        bool preserveRegistration = false)
    {
        var cleanupErrors = new List<string>();
        var preserveOwnershipMarker = false;
        var installPathExists = Directory.Exists(installPath) || File.Exists(installPath);
        var list = await ctx.Commands.RunAsyncAllowingInheritedPipeHandleEscape(
            WslConstants.WslExePath,
            ["--list", "--quiet"],
            TimeSpan.FromSeconds(15),
            ct: ct);
        var registrationStateKnown = list.ExitCode == 0;
        var distroExists = registrationStateKnown && WslInstallSupport.ContainsDistro(list.Stdout, distro);
        var canDeleteInstallPath = registrationStateKnown && !distroExists;

        if (!ctx.IsUninstalling && preserveRegistration && (!registrationStateKnown || distroExists))
        {
            ctx.Logger.Warn(
                $"Leaving WSL distro '{distro}' in place because the post-install distro list did not complete.");
            if (distroExists)
            {
                preserveOwnershipMarker = true;
            }

            canDeleteInstallPath = false;
        }
        else if (ctx.IsUninstalling)
        {
            if (!(registrationStateKnown && !distroExists))
                canDeleteInstallPath = await TryUnregisterPartialInstall(ctx, distro, cleanupErrors, ct);
        }
        else if (!registrationStateKnown)
        {
            ctx.Logger.Warn($"Partial install cleanup could not list WSL distros (exit {list.ExitCode}); refusing to unregister '{distro}'");
        }
        else if (distroExists && _createdRegistrationThisAttempt)
        {
            if (!ManagedDistroOwnership.HasRegisteredDistroEvidence(
                    ctx.DataDir,
                    ctx.LocalDataDir,
                    distro,
                    installPath,
                    _registrationInspector,
                    out var registrationFailure))
            {
                ctx.Logger.Warn(
                    $"Refusing to unregister '{distro}' because the live WSL registration is not this install: {registrationFailure}");
                cleanupErrors.Add(
                    $"refusing to unregister '{distro}' because the live WSL registration is not this install: {registrationFailure}");
            }
            else
            {
                canDeleteInstallPath = await TryUnregisterPartialInstall(ctx, distro, cleanupErrors, ct);
            }
        }
        else if (distroExists)
        {
            ctx.Logger.Warn($"Refusing to unregister '{distro}' because this install did not create it");
            cleanupErrors.Add($"refusing to unregister '{distro}' because this install did not create it");
        }

        if (!canDeleteInstallPath)
        {
            if (!registrationStateKnown)
            {
                cleanupErrors.Insert(0,
                    $"could not confirm whether distro '{distro}' is still registered: {FirstNonEmpty(list.Stderr, list.Stdout)}");
            }

            if (installPathExists && !preserveOwnershipMarker)
            {
                cleanupErrors.Add(
                    $"skipped deleting app-owned install path '{installPath}' until distro '{distro}' is confirmed unregistered");
            }
        }
        else if (installPathExists)
        {
            var delete = await CleanupStaleDistroStep.DeleteDistroDirectoryWithRetries(ctx, distro, installPath, ct);
            if (!delete.IsSuccess)
                cleanupErrors.Add(delete.Message ?? "install directory cleanup failed");
        }

        if (cleanupErrors.Count == 0)
        {
            if (!preserveOwnershipMarker)
            {
                ManagedDistroOwnership.DeleteMarker(
                    ctx.LocalDataDir,
                    distro,
                    installPath);
            }

            return "";
        }

        return $" Partial app-owned distro cleanup also failed: {string.Join("; ", cleanupErrors)}";
    }

    private static async Task<bool> TryUnregisterPartialInstall(SetupContext ctx, string distro, List<string> cleanupErrors, CancellationToken ct)
    {
        var terminate = await ctx.Commands.RunAsync(WslConstants.WslExePath, ["--terminate", distro], TimeSpan.FromSeconds(30), ct: ct);
        if (terminate.ExitCode != 0 && !IsMissingDistroResult(terminate))
            ctx.Logger.Warn($"Targeted terminate for '{distro}' failed before unregister (exit {terminate.ExitCode}): {FirstNonEmpty(terminate.Stderr, terminate.Stdout)}");

        var unregister = await ctx.Commands.RunAsync(WslConstants.WslExePath, ["--unregister", distro], TimeSpan.FromSeconds(60), ct: ct);
        if (unregister.ExitCode == 0 || IsMissingDistroResult(unregister))
            return true;

        ctx.Logger.Warn($"Partial install unregister failed (exit {unregister.ExitCode}); retrying targeted termination");
        terminate = await ctx.Commands.RunAsync(WslConstants.WslExePath, ["--terminate", distro], TimeSpan.FromSeconds(30), ct: ct);
        if (terminate.ExitCode != 0 && !IsMissingDistroResult(terminate))
            ctx.Logger.Warn($"Targeted terminate retry for '{distro}' failed (exit {terminate.ExitCode}): {FirstNonEmpty(terminate.Stderr, terminate.Stdout)}");

        unregister = await ctx.Commands.RunAsync(WslConstants.WslExePath, ["--unregister", distro], TimeSpan.FromSeconds(60), ct: ct);
        if (unregister.ExitCode == 0 || IsMissingDistroResult(unregister))
            return true;

        cleanupErrors.Add($"unregister exit {unregister.ExitCode}: {FirstNonEmpty(unregister.Stderr, unregister.Stdout)}");
        return false;
    }

    private static bool IsMissingDistroResult(CommandResult result)
    {
        if (result.ExitCode == 0)
            return false;

        var output = FirstNonEmpty(result.Stderr, result.Stdout);
        return output.Contains("There is no distribution with the supplied name", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("WSL_E_DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase);
    }

    private static string FirstNonEmpty(params string[] values)
        => values.Select(v => v.Trim()).FirstOrDefault(v => v.Length > 0) ?? "no output";

    public override async Task RollbackAsync(SetupContext ctx, CancellationToken ct)
    {
        var distro = ctx.DistroName!;

        if (!DistroInstallPathPolicy.TryGetManagedInstallPath(ctx.LocalDataDir, distro, out var vhdDir, out var pathError))
            throw new IOException($"[Uninstall] Refusing WSL rollback filesystem cleanup: {pathError}");

        // Execute's partial cleanup is reached only after creation starts; pipeline
        // rollback also runs when Execute refuses pre-existing state.
        if (!ctx.IsUninstalling && !_createdRegistrationThisAttempt)
        {
            ctx.Logger.Warn(
                $"Preserving WSL distro '{distro}', install path, ownership marker, and parent directory because this attempt did not start creating it.");
            return;
        }

        var preserveRegistration = _preserveRegistrationOnRollback;
        _preserveRegistrationOnRollback = false;
        var cleanupError = await CleanupPartialInstall(ctx, distro, vhdDir, ct, preserveRegistration);
        if (cleanupError.Length > 0)
            throw new IOException($"[Uninstall] Refusing unsafe WSL rollback cleanup.{cleanupError}");

        if (!DistroInstallPathPolicy.TryGetManagedInstallPath(
                ctx.LocalDataDir,
                distro,
                out var revalidatedPath,
                out pathError))
        {
            throw new IOException($"[Uninstall] Refusing WSL parent cleanup: {pathError}");
        }

        var wslDir = Path.GetDirectoryName(revalidatedPath)!;
        if (Directory.Exists(wslDir) &&
            !new DirectoryInfo(wslDir).Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            !Directory.EnumerateFileSystemEntries(wslDir).Any())
        {
            Directory.Delete(wslDir);
            ctx.Logger.Info("[Uninstall] Deleted empty wsl\\ parent directory");
        }
    }
}
