using System.Diagnostics;

namespace OpenClaw.SetupEngine;

/// <summary>
/// Bounds the elevated <c>wsl.exe --install --no-distribution</c> wait.
/// An unelevated parent may be unable to stop that process. A deadline still
/// ends the setup step instead of waiting forever.
/// </summary>
internal static class WslPlatformInstallDeadline
{
    /// <summary>Positive seconds. Unset, blank, or invalid keeps <see cref="DefaultTimeout"/>.</summary>
    internal const string TimeoutEnvironmentVariable = "OPENCLAW_WSL_PLATFORM_INSTALL_TIMEOUT";

    /// <summary>
    /// Matches the fresh distro install bound. A CI <c>wsl --install</c> was observed
    /// finishing in about 201 seconds.
    /// </summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan StopObservation = TimeSpan.FromSeconds(2);

    internal readonly record struct Wait(bool Exited, bool Stopped, int? ExitCode);

    internal static TimeSpan Resolve()
    {
        var raw = Environment.GetEnvironmentVariable(TimeoutEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultTimeout;

        if (int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0 &&
            seconds <= int.MaxValue / 1000)
            return TimeSpan.FromSeconds(seconds);

        Trace.TraceWarning(
            "Ignoring {0}='{1}': expected a positive integer of at most {2}s. Using the default {3}-minute WSL platform install timeout.",
            TimeoutEnvironmentVariable,
            raw,
            int.MaxValue / 1000,
            (int)DefaultTimeout.TotalMinutes);
        return DefaultTimeout;
    }

    /// <summary>
    /// Waits until <paramref name="process"/> exits, the caller cancels, or
    /// <paramref name="timeout"/> elapses. Caller cancellation still propagates
    /// after a stop attempt. A deadline returns instead of throwing.
    /// <paramref name="stop"/> is the test seam for a parent that cannot stop
    /// the elevated process. Production leaves it null.
    /// </summary>
    internal static async Task<Wait> WaitAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken ct,
        Func<Process, bool>? stop = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return new Wait(true, true, ReadExitCode(process));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await StopAndObserveAsync(process, stop).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (ReadExitCode(process) is int exitCode)
                return new Wait(true, true, exitCode);

            var stopped = await StopAndObserveAsync(process, stop).ConfigureAwait(false);
            return new Wait(false, stopped, stopped ? ReadExitCode(process) : null);
        }
    }

    private static async Task<bool> StopAndObserveAsync(Process process, Func<Process, bool>? stop)
    {
        if (!TryKill(process, stop))
            return false;
        if (HasExited(process))
            return true;

        try
        {
            using var observe = new CancellationTokenSource(StopObservation);
            await process.WaitForExitAsync(observe.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return HasExited(process);
        }
    }

    private static bool TryKill(Process process, Func<Process, bool>? stop)
    {
        try
        {
            if (stop is not null)
                return stop(process);
            if (!HasExited(process))
                process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (IsBestEffortStopFailure(ex))
        {
            Trace.TraceWarning(
                "WSL platform install could not be stopped ({0}).",
                ex.GetType().Name);
            return false;
        }
    }

    // Kill(entireProcessTree: true) wraps access-denied failures from the
    // Windows process tree in AggregateException. Those are a refused stop,
    // not a setup crash, and must not replace caller cancellation.
    private static bool IsBestEffortStopFailure(Exception ex)
    {
        if (ex is AggregateException aggregate)
        {
            var inners = aggregate.Flatten().InnerExceptions;
            return inners.Count > 0 && inners.All(IsBestEffortStopFailure);
        }

        return ex is System.ComponentModel.Win32Exception
            or InvalidOperationException
            or NotSupportedException;
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static int? ReadExitCode(Process process) =>
        HasExited(process) ? process.ExitCode : null;
}
