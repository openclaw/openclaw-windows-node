using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Services;

internal interface IUpdateBackend : IUpdateCheckBoundary
{
    string? GetChangelog();

    /// <summary>
    /// Downloads and installs exactly <paramref name="release"/>, a candidate this
    /// backend returned, whatever a later check has selected since.
    /// </summary>
    Task<bool> DownloadAndInstallAsync(UpdateReleaseCandidate release, Action downloadCompleted);
}

/// <summary>
/// Owns an optional updater for one app lifetime. Call only after channel
/// admission; dependency failures stay unavailable until the app restarts.
/// </summary>
internal sealed class UpdateBackendLoader(Func<IUpdateBackend> factory)
{
    internal const string ReleasesUrl = "https://github.com/openclaw/openclaw-windows-node/releases/latest";
    private IUpdateBackend? _backend;
    public Exception? Failure { get; private set; }

    public IUpdateBackend? Load()
    {
        if (Failure is not null)
            return null;

        try
        {
            return _backend ??= new SerializedUpdateBackend(factory());
        }
        catch (Exception ex) when (IsDependencyFailure(ex))
        {
            MarkUnavailable(ex);
            return null;
        }
    }

    public void MarkUnavailable(Exception error)
    {
        Failure = error;
        _backend = null;
    }

    public static bool IsDependencyFailure(Exception error) => error switch
    {
        FileLoadException file => IsAssemblyName(file.FileName),
        FileNotFoundException file => IsAssemblyName(file.FileName),
        BadImageFormatException or TypeLoadException or MissingMemberException or DllNotFoundException => true,
        TypeInitializationException { InnerException: { } inner } => IsDependencyFailure(inner),
        _ => false
    };

    private static bool IsAssemblyName(string? name) =>
        string.IsNullOrEmpty(name) ||
        name.Contains(", Version=", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(", Culture=", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(", PublicKeyToken=", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
        (!Path.IsPathRooted(name) && string.IsNullOrEmpty(Path.GetExtension(name)));

    /// <summary>
    /// The release updater keeps one selection and refuses to download while a
    /// check is running. Run its checks and installs one at a time so a check
    /// started while the prompt was open cannot make the approved download fail.
    /// </summary>
    private sealed class SerializedUpdateBackend(IUpdateBackend inner) : IUpdateBackend
    {
        private readonly SemaphoreSlim _operation = new(1, 1);

        public async Task<bool> CheckForUpdatesAsync()
        {
            await _operation.WaitAsync();
            try
            {
                return await inner.CheckForUpdatesAsync();
            }
            finally
            {
                _operation.Release();
            }
        }

        public async Task<bool> DownloadAndInstallAsync(
            UpdateReleaseCandidate release,
            Action downloadCompleted)
        {
            await _operation.WaitAsync();
            try
            {
                return await inner.DownloadAndInstallAsync(release, downloadCompleted);
            }
            finally
            {
                _operation.Release();
            }
        }

        public string? GetChangelog() => inner.GetChangelog();

        public UpdateReleaseCandidate? GetSelectedRelease() => inner.GetSelectedRelease();

        public IEnumerable<UpdateReleaseCandidate> GetReleaseCandidates() =>
            inner.GetReleaseCandidates();
    }
}