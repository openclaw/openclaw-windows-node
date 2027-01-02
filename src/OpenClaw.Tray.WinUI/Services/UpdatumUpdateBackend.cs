using OpenClaw.Shared;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using Updatum;

namespace OpenClawTray.Services;

internal sealed class UpdatumUpdateBackend : IUpdateBackend
{
    private readonly UpdatumManager _updater;
    private readonly Func<UpdatumDownloadedAsset, Task> _install;

    public UpdatumUpdateBackend()
        : this(new UpdatumManager("openclaw", "openclaw-windows-node")
        {
            FetchOnlyLatestRelease = true,
            InstallUpdateSingleFileExecutableName = "OpenClaw.Tray.WinUI",
        })
    {
    }

    internal UpdatumUpdateBackend(UpdatumManager updater, Func<UpdatumDownloadedAsset, Task>? install = null)
    {
        _updater = updater;
        _install = install ?? (asset => _updater.InstallUpdateAsync(asset));
        // The download inactivity deadline restarts on DownloadedBytes changes, so
        // report every body chunk rather than Updatum's default of every 100 ms.
        _updater.DownloadProgressUpdateFrequencySeconds = 0;
    }

    public Task<bool> CheckForUpdatesAsync() => _updater.CheckForUpdatesAsync();

    public string? GetChangelog() => _updater.GetChangelog(true);

    public async Task<bool> DownloadAndInstallAsync(
        Action downloadCompleted,
        CancellationToken cancellationToken = default,
        Action<long>? downloadedBytesChanged = null)
    {
        void ReportDownloadedBytes(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(UpdatumManager.DownloadedBytes))
                downloadedBytesChanged?.Invoke(_updater.DownloadedBytes);
        }

        UpdatumDownloadedAsset? downloadedAsset;
        _updater.PropertyChanged += ReportDownloadedBytes;
        try
        {
            downloadedAsset = await _updater.DownloadUpdateAsync(cancellationToken);
        }
        finally
        {
            _updater.PropertyChanged -= ReportDownloadedBytes;
        }

        // A close or deadline can win after the last body read and before this
        // continuation. Installing then would restart the app for a canceled update.
        // The success path closes the window, which cancels this same token, so
        // the check has to happen before that close.
        UpdateDownloadCancellation.ThrowIfCanceledAfterDownload(downloadedAsset?.FilePath, cancellationToken);
        downloadCompleted();
        if (downloadedAsset == null || !File.Exists(downloadedAsset.FilePath))
        {
            Logger.Error("Update download failed or file missing");
            return false;
        }

        Logger.Info("Installing update and restarting...");
        await _install(downloadedAsset);
        return true;
    }

    public UpdateReleaseCandidate? GetSelectedRelease() =>
        _updater.LatestRelease is { } release
            ? CreateCandidate(release)
            : null;

    public IEnumerable<UpdateReleaseCandidate> GetReleaseCandidates()
    {
        foreach (var release in _updater.Releases)
            yield return CreateCandidate(release);
    }

    private UpdateReleaseCandidate CreateCandidate(Octokit.Release release) => new(
        release.TagName,
        release.Body,
        HasTrustedMetadata: true,
        release.Draft,
        release.Prerelease,
        release.PublishedAt is not null,
        () => _updater.GetCompatibleReleaseAsset(release) is not null,
        () => _updater.ForceTriggerUpdateFromRelease(release));
}
