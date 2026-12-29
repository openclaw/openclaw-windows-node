using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace OpenClaw.SetupEngine;

/// <summary>
/// Reads the listener port a Companion-managed WSL gateway is configured to use.
/// Tailscale Serve stores the chat URL on port 443, so Local AI recovery cannot
/// take the listener port from that URL. Setup writes the listener with
/// <c>openclaw config set gateway.port</c>. This read uses the matching
/// <c>openclaw config get gateway.port --json</c> command. A missing, timed out,
/// or unparsable result stays unresolved so recovery can fail closed. The saved
/// chat URL is not rewritten.
///
/// <example>
/// int? port = await ManagedGatewayListenerPort.TryReadAsync(distroName, config.Wsl.User, false, cancellationToken);
/// </example>
/// </summary>
public static class ManagedGatewayListenerPort
{
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

    // No shell variables. wsl.exe expands $ references in bash -c argv before bash starts.
    // PATH matches the directory InstallCliStep puts openclaw on, without clearing HOME.
    internal const string ReadCommand =
        "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin openclaw config get gateway.port --json";

    /// <summary>Reads the same Linux profile that setup uses for Gateway configuration writes.</summary>
    public static async Task<int?> TryReadAsync(
        string distroName, string user, bool requireDefaultUser, CancellationToken cancellationToken)
    {
        using var logger = new SetupLogger(filePath: null, LogLevel.Warn);
        return await TryReadAsync(new CommandRunner(logger), distroName, user, requireDefaultUser, cancellationToken);
    }

    internal static async Task<int?> TryReadAsync(
        ICommandRunner runner, string distroName, string user, bool requireDefaultUser, CancellationToken cancellationToken)
    {
        if (!IsSafeDistroName(distroName) || !WslConfig.IsValidLinuxUserName(user))
            return null;

        CommandResult result;
        try
        {
            var remaining = ReadTimeout;
            if (requireDefaultUser)
            {
                // In-window Use publishes through the tray's default-user WSL transport.
                var start = Stopwatch.GetTimestamp();
                var identity = await runner.RunInWslAsync(
                    distroName, "/usr/bin/id -un", remaining, ct: cancellationToken).WaitAsync(cancellationToken);
                remaining -= Stopwatch.GetElapsedTime(start);
                if (identity.TimedOut || identity.ExitCode != 0 || identity.Stdout.Trim() != user ||
                    remaining <= TimeSpan.Zero)
                    return null;
            }
            result = await runner.RunInWslAsync(
                distroName,
                ReadCommand,
                remaining,
                ct: cancellationToken,
                user: user).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException
            or System.ComponentModel.Win32Exception)
        {
            return null;
        }

        if (result.TimedOut || result.ExitCode != 0)
            return null;
        return Parse(result.Stdout);
    }

    internal static int? Parse(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        var line = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        if (string.IsNullOrEmpty(line))
            return null;

        try
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind == JsonValueKind.Number &&
                document.RootElement.TryGetInt32(out var number))
                return IsTcpPort(number) ? number : null;
            if (document.RootElement.ValueKind == JsonValueKind.String &&
                int.TryParse(document.RootElement.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var text))
                return IsTcpPort(text) ? text : null;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsTcpPort(int port) => port is >= 1 and <= 65535;

    private static bool IsSafeDistroName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        string.Equals(name, name.Trim(), StringComparison.Ordinal) &&
        name.Length <= 64 &&
        char.IsAsciiLetterOrDigit(name[0]) &&
        char.IsAsciiLetterOrDigit(name[^1]) &&
        name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-');
}
