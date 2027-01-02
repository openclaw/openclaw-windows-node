using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Services;

internal readonly record struct DownloadAttempt(bool Installed, bool IndependentCancellation)
{
    public bool ResponseHeaderTimedOut { get; init; }
};

/// <summary>
/// Separates a window close or download deadline from an HttpClient timeout.
/// Updatum reports that timeout as <see cref="TaskCanceledException"/> without
/// canceling the caller token.
/// </summary>
internal static class UpdateDownloadCancellation
{
    /// <summary>
    /// A window close already requested when the download throws stays a user
    /// cancel if the inactivity timer fires while cleanup closes the window.
    /// </summary>
    internal static bool StoppedForInactivity(bool windowAlreadyClosed, bool deadlineExpired) =>
        deadlineExpired && !windowAlreadyClosed;

    internal static async Task<DownloadAttempt> FinishAsync(Task<bool> download, CancellationToken callerToken)
    {
        try
        {
            return new DownloadAttempt(await download.ConfigureAwait(false), false);
        }
        // HttpClient has already identified a timeout even if the window closes
        // before the UI continuation observes the failed request.
        catch (OperationCanceledException ex) when (
            !callerToken.IsCancellationRequested || ex.InnerException is TimeoutException)
        {
            return new DownloadAttempt(false, true) { ResponseHeaderTimedOut = true };
        }
    }

    /// <summary>
    /// A close or deadline can win after the last body read and before the download
    /// call returns. Delete that finished file, best effort, so a canceled update
    /// leaves no installer in the temp folder, then report the cancellation.
    /// </summary>
    internal static void ThrowIfCanceledAfterDownload(string? downloadedFile, CancellationToken callerToken)
    {
        if (!callerToken.IsCancellationRequested)
            return;

        if (!string.IsNullOrEmpty(downloadedFile))
        {
            try
            {
                File.Delete(downloadedFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"[Update] Could not delete the canceled update download: {ex.Message}");
            }
        }

        callerToken.ThrowIfCancellationRequested();
    }
}
