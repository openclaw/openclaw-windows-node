using System;
using System.Diagnostics;
using System.Globalization;

namespace OpenClawTray.Services;

/// <summary>
/// Cancels one portable update download after <see cref="DefaultTimeout"/> passes
/// with no new body bytes. Header arrival is not progress, so a body that stalls
/// after the headers still ends here. Each increase in downloaded bytes restarts
/// the wait, so a slow download that keeps receiving bytes is never canceled.
/// </summary>
internal sealed class UpdateDownloadInactivityCanceledException : OperationCanceledException
{
    public UpdateDownloadInactivityCanceledException()
        : base("Update download inactivity deadline expired.")
    {
    }
}

internal sealed class UpdateDownloadHeaderTimedOutException : Exception
{
    public UpdateDownloadHeaderTimedOutException()
        : base("Update download response headers timed out.")
    {
    }
}

internal sealed class UpdateDownloadDeadline : IDisposable
{
    /// <summary>Seconds override for <see cref="DefaultTimeout"/>. Unset or blank
    /// keeps the default. A positive integer of at most <c>int.MaxValue / 1000</c>
    /// is accepted. Any other value keeps the default.</summary>
    internal const string TimeoutEnvironmentVariable = "OPENCLAW_UPDATE_DOWNLOAD_TIMEOUT";

    /// <summary>Longest wait for the next downloaded bytes, including a body that
    /// sends headers and then stalls.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private readonly CancellationTokenSource _expired;
    private readonly TimeSpan _timeout;
    private long _downloadedBytes;

    internal UpdateDownloadDeadline(TimeSpan timeout, TimeProvider timeProvider)
    {
        _timeout = timeout;
        _expired = new CancellationTokenSource(timeout, timeProvider);
    }

    /// <summary>Starts the deadline configured by <see cref="TimeoutEnvironmentVariable"/>.</summary>
    internal static UpdateDownloadDeadline Start() => new(Resolve(), TimeProvider.System);

    /// <summary>Canceled when the download goes <see cref="DefaultTimeout"/> (or the
    /// configured override) without new bytes.</summary>
    internal CancellationToken Token => _expired.Token;

    /// <summary>Restarts the wait when <paramref name="downloadedBytes"/> is larger than
    /// any earlier report. A repeated or reset count is not progress.</summary>
    internal void ReportDownloadedBytes(long downloadedBytes)
    {
        long previous;
        do
        {
            previous = Interlocked.Read(ref _downloadedBytes);
            if (downloadedBytes <= previous)
                return;
        }
        while (Interlocked.CompareExchange(ref _downloadedBytes, downloadedBytes, previous) != previous);

        try { _expired.CancelAfter(_timeout); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose() => _expired.Dispose();

    internal static TimeSpan Resolve() =>
        Resolve(Environment.GetEnvironmentVariable(TimeoutEnvironmentVariable));

    internal static TimeSpan Resolve(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultTimeout;

        if (int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0 &&
            seconds <= int.MaxValue / 1000)
            return TimeSpan.FromSeconds(seconds);

        Trace.TraceWarning(
            "Ignoring {0}='{1}': expected a positive integer of at most {2}s. Using the default {3}-minute update download inactivity timeout.",
            TimeoutEnvironmentVariable,
            raw,
            int.MaxValue / 1000,
            (int)DefaultTimeout.TotalMinutes);
        return DefaultTimeout;
    }
}