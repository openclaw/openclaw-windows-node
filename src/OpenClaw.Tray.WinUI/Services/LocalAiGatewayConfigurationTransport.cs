// WSL execution seam for `openclaw` configuration commands against the single
// setup-managed Local AI Gateway distro. LocalAiGatewayProviderCoordinator
// (the only caller) owns publication, fallback, and endpoint-lifetime policy;
// this module only runs commands and reports raw outcomes, and it revalidates
// the pinned distro before every call.
//
// Example:
//   ILocalAiGatewayConfigurationTransport transport =
//       new WslLocalAiGatewayConfigurationTransport(commands, distroResolver);
//
//   // One `openclaw` CLI invocation, e.g. `openclaw gateway restart`:
//   LocalAiGatewayCommandOutcome outcome = await transport.RunAsync(
//       ["gateway", "restart"], cancellationToken);
//   if (!outcome.Routed)
//       return outcome.Detail;               // distro unresolved; nothing ran
//   if (!outcome.Result!.Success)
//       return outcome.Result.StandardError; // nonzero exit, timeout, or indeterminate
//
//   // Atomic config apply: dry-run then apply a JSON batch string.
//   LocalAiGatewayCommandOutcome applied = await transport.ApplyBatchAsync(
//       batchJson, cancellationToken);
//
//   // Schema check only: the same dry-run, with no write.
//   LocalAiGatewayCommandOutcome accepted = await transport.ValidateBatchAsync(
//       batchJson, cancellationToken);
//
// Routed is false only when the pinned distro is missing, ambiguous, or
// drifted, so the command never started and Detail holds the resolver's
// reason. Routed true means the CLI ran; Result carries ExitCode,
// StandardOutput, StandardError, TimedOut, and OutcomeIndeterminate, and
// Success holds only for exit code 0 with no timeout or indeterminate
// outcome. ApplyBatchAsync pipes its sh script over stdin because wsl.exe
// expands $var references in argv before the Linux shell runs
// (docs/WSL_EXE_ARGV_PITFALL.md).
using OpenClaw.Connection;
using System.Text;

namespace OpenClawTray.Services;

internal sealed record LocalAiGatewayCommandResult(
    int ExitCode, string StandardOutput, string StandardError,
    bool TimedOut = false, bool OutcomeIndeterminate = false)
{
    public bool Success => ExitCode == 0 && !TimedOut && !OutcomeIndeterminate;
}

internal sealed record LocalAiGatewayCommandOutcome(
    LocalAiGatewayCommandResult? Result, string? Detail)
{
    public bool Routed => Result is not null;
}

/// <summary>
/// Configuration execution only. The provider coordinator retains publication,
/// fallback and endpoint-lifetime policy; each transport revalidates its pinned owner.
/// </summary>
internal interface ILocalAiGatewayConfigurationTransport
{
    Task<LocalAiGatewayCommandOutcome> RunAsync(
        IReadOnlyList<string> arguments, CancellationToken cancellationToken);
    Task<LocalAiGatewayCommandOutcome> ApplyBatchAsync(
        string batch, CancellationToken cancellationToken);
    /// <summary>Validates a batch against the installed Gateway schema without writing it.</summary>
    Task<LocalAiGatewayCommandOutcome> ValidateBatchAsync(
        string batch, CancellationToken cancellationToken);
}

internal sealed class WslLocalAiGatewayConfigurationTransport(
    IWslCommandRunner commands,
    ILocalAiGatewayDistroResolver distroResolver) : ILocalAiGatewayConfigurationTransport
{
    private const string FixedPath = "/home/openclaw/.openclaw/bin:/opt/openclaw/bin:/usr/local/bin:/usr/bin:/bin";

    public Task<LocalAiGatewayCommandOutcome> RunAsync(
        IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var command = new List<string>(arguments.Count + 3)
        {
            "/usr/bin/env",
            $"PATH={FixedPath}",
            "openclaw",
        };
        command.AddRange(arguments);
        return RunInManagedDistroAsync(command, cancellationToken);
    }

    public Task<LocalAiGatewayCommandOutcome> ApplyBatchAsync(
        string batch, CancellationToken cancellationToken) =>
        RunBatchAsync(batch, apply: true, cancellationToken);

    public Task<LocalAiGatewayCommandOutcome> ValidateBatchAsync(
        string batch, CancellationToken cancellationToken) =>
        RunBatchAsync(batch, apply: false, cancellationToken);

    private Task<LocalAiGatewayCommandOutcome> RunBatchAsync(
        string batch, bool apply, CancellationToken cancellationToken)
    {
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(batch));
        // stdin prevents wsl.exe from expanding the Linux temporary-file variable.
        string script =
            "set -e\n" +
            "batch_file=\"$(mktemp)\"\n" +
            "trap 'rm -f \"$batch_file\"' EXIT\n" +
            $"printf '%s' '{encoded}' | base64 -d > \"$batch_file\"\n" +
            "OPENCLAW_SUPPRESS_NOTES=1 openclaw config set --batch-file \"$batch_file\" --dry-run --json\n" +
            (apply ? "openclaw config set --batch-file \"$batch_file\"\n" : string.Empty);
        return RunInManagedDistroAsync(
            ["/usr/bin/env", $"PATH={FixedPath}", "/bin/sh", "-s"],
            cancellationToken, script);
    }

    private async Task<LocalAiGatewayCommandOutcome> RunInManagedDistroAsync(
        IReadOnlyList<string> command, CancellationToken cancellationToken,
        string? standardInput = null)
    {
        LocalAiGatewayDistroResolution resolution = distroResolver.Resolve();
        if (!resolution.Success)
            return new(null, resolution.Detail);

        WslCommandResult result = await commands.RunInDistroAsync(
            resolution.DistroName!, command, cancellationToken, standardInput: standardInput)
            .ConfigureAwait(false);
        return new(new(result.ExitCode, result.StandardOutput, result.StandardError,
            result.TimedOut, result.OutcomeIndeterminate), null);
    }
}
