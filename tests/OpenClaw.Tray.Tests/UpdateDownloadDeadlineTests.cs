using System.Net;
using System.Net.Sockets;
using System.Text;
using Octokit;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Services;
using Updatum;

namespace OpenClaw.Tray.Tests;

public sealed class UpdateDownloadDeadlineTests
{
    [Fact]
    public void UnsetValue_UsesTenMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), UpdateDownloadDeadline.Resolve(null));
        Assert.Equal(TimeSpan.FromMinutes(10), UpdateDownloadDeadline.Resolve("  "));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData(" 30 ", 30)]
    [InlineData("2147483", 2147483)]
    public void PositiveSeconds_AreAccepted(string raw, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), UpdateDownloadDeadline.Resolve(raw));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    [InlineData("1.5")]
    [InlineData("2147484")]
    public void InvalidValues_KeepTheDefault(string raw)
    {
        Assert.Equal(UpdateDownloadDeadline.DefaultTimeout, UpdateDownloadDeadline.Resolve(raw));
    }

    [Fact]
    public void NoNewBytes_CancelsAtTheInactivityTimeout()
    {
        var clock = new ManualTimeProvider();
        using var deadline = new UpdateDownloadDeadline(TimeSpan.FromMinutes(10), clock);

        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromMilliseconds(1));
        Assert.False(deadline.Token.IsCancellationRequested);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public void NewBytes_RestartTheWaitAndRepeatedCountsDoNot()
    {
        var clock = new ManualTimeProvider();
        using var deadline = new UpdateDownloadDeadline(TimeSpan.FromMinutes(10), clock);

        // A slow download that keeps receiving bytes outlasts the timeout in total.
        for (var chunk = 1; chunk <= 6; chunk++)
        {
            clock.Advance(TimeSpan.FromMinutes(9));
            deadline.ReportDownloadedBytes(chunk * 1024);
        }
        Assert.False(deadline.Token.IsCancellationRequested);

        clock.Advance(TimeSpan.FromMinutes(9));
        deadline.ReportDownloadedBytes(6 * 1024);
        deadline.ReportDownloadedBytes(0);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(deadline.Token.IsCancellationRequested);

        deadline.ReportDownloadedBytes(7 * 1024);
        Assert.True(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task HeaderTimeoutWithoutTheCallerToken_StaysAFailedDownload()
    {
        using var caller = new CancellationTokenSource();
        var timedOut = await UpdateDownloadCancellation.FinishAsync(
            Task.FromException<bool>(new TaskCanceledException("response headers")),
            caller.Token);
        Assert.False(timedOut.Installed);
        Assert.True(timedOut.IndependentCancellation);
        Assert.True(timedOut.ResponseHeaderTimedOut);

        caller.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            UpdateDownloadCancellation.FinishAsync(
                Task.FromException<bool>(new TaskCanceledException("response headers")),
                caller.Token));
    }

    [Fact]
    public async Task HeaderTimeoutBeforeWindowClose_StaysAFailedDownload()
    {
        using var caller = new CancellationTokenSource();
        var timeout = Task.FromException<bool>(
            new TaskCanceledException("response headers", new TimeoutException()));

        // The UI can close the window before the backend resumes from the HTTP failure.
        caller.Cancel();
        var attempt = await UpdateDownloadCancellation.FinishAsync(timeout, caller.Token);
        Assert.False(attempt.Installed);
        Assert.True(attempt.IndependentCancellation);
        Assert.True(attempt.ResponseHeaderTimedOut);
    }

    [Fact]
    public void CancelAfterDownload_DeletesOnlyACanceledDownload()
    {
        var kept = Path.Combine(Path.GetTempPath(), $"openclaw-update-kept-{Guid.NewGuid():N}.bin");
        var canceled = Path.Combine(Path.GetTempPath(), $"openclaw-update-canceled-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(kept, [1]);
        File.WriteAllBytes(canceled, [1]);
        try
        {
            UpdateDownloadCancellation.ThrowIfCanceledAfterDownload(kept, CancellationToken.None);
            Assert.True(File.Exists(kept));

            Assert.ThrowsAny<OperationCanceledException>(() =>
                UpdateDownloadCancellation.ThrowIfCanceledAfterDownload(canceled, new CancellationToken(canceled: true)));
            Assert.False(File.Exists(canceled));
        }
        finally
        {
            File.Delete(kept);
            File.Delete(canceled);
        }
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void UserCloseStaysACancelWhenTheDeadlineFiresDuringCleanup(
        bool windowAlreadyClosed, bool deadlineExpired, bool reportTimeout)
    {
        Assert.Equal(
            reportTimeout,
            UpdateDownloadCancellation.StoppedForInactivity(windowAlreadyClosed, deadlineExpired));
    }

    [Fact]
    public void ClosingTheWindowAndTheDeadlineCancelTheDownload()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var coordinator = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Services", "UpdateCoordinator.cs"));
        var dialog = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Dialogs", "DownloadProgressDialog.cs"));

        Assert.Contains("using var downloadDeadline = UpdateDownloadDeadline.Start();", coordinator, StringComparison.Ordinal);
        Assert.Contains("downloadDeadline.Token, windowClosed.Token", coordinator, StringComparison.Ordinal);
        Assert.Contains("downloadDeadline.ReportDownloadedBytes", coordinator, StringComparison.Ordinal);
        Assert.Contains("progressDialog.Closed += CancelBecauseWindowClosed", coordinator, StringComparison.Ordinal);
        Assert.Contains("UpdateDownloadCancellation.FinishAsync(", coordinator, StringComparison.Ordinal);
        Assert.Contains("throw new UpdateDownloadInactivityCanceledException();", coordinator, StringComparison.Ordinal);
        Assert.Contains("catch (UpdateDownloadInactivityCanceledException)", coordinator, StringComparison.Ordinal);
        Assert.Contains("Detail = UpdateCommandCenterInfo.DownloadTimedOutDetail", coordinator, StringComparison.Ordinal);
        Assert.Contains("Detail = \"download canceled\"", coordinator, StringComparison.Ordinal);
        // Retire this source guard when an ordinary-startup trace shows the timeout
        // window and a progress-window close that races the inactivity deadline.
        var timeoutStart = coordinator.IndexOf("catch (UpdateDownloadInactivityCanceledException)", StringComparison.Ordinal);
        var timeoutCatch = coordinator[
            timeoutStart..
            coordinator.IndexOf("catch (OperationCanceledException)", timeoutStart, StringComparison.Ordinal)];
        Assert.Contains("await new UpdateDownloadTimeoutDialog().ShowAsync()", timeoutCatch, StringComparison.Ordinal);
        var closeReason = coordinator.IndexOf(
            "var closedByUser = windowClosed.IsCancellationRequested;", StringComparison.Ordinal);
        var closeCatch = coordinator[closeReason..(closeReason + 320)];
        Assert.True(closeCatch.IndexOf("windowClosed.IsCancellationRequested", StringComparison.Ordinal)
            < closeCatch.IndexOf("TryCloseProgressDialog", StringComparison.Ordinal));
        Assert.Contains("StoppedForInactivity(", closeCatch, StringComparison.Ordinal);
        var notice = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Dialogs", "UpdateDownloadTimeoutDialog.cs"));
        Assert.Contains("Update_Title_DownloadTimedOut", notice, StringComparison.Ordinal);
        Assert.Contains("Update_Message_DownloadTimedOut", notice, StringComparison.Ordinal);
        Assert.Contains("Menu_CheckForUpdates", notice, StringComparison.Ordinal);
        Assert.Contains("CenterOnScreen()", notice, StringComparison.Ordinal);
        Assert.Contains("_window.Closed +=", dialog, StringComparison.Ordinal);
        Assert.Equal("OPENCLAW_UPDATE_DOWNLOAD_TIMEOUT", UpdateDownloadDeadline.TimeoutEnvironmentVariable);
        Assert.Equal("download timed out", UpdateCommandCenterInfo.DownloadTimedOutDetail);
    }

    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialBody_WindowCloseOrInactivityCancelsWithoutInstalling(bool closeWindow)
    {
        var assetName = $"openclaw-update-stall-{Guid.NewGuid():N}.bin";
        var tempFile = Path.Combine(Path.GetTempPath(), assetName);
        var sendBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = ServeAsync(listener, completeBody: false, released.Task, sendBody.Task);
        try
        {
            var clock = new ManualTimeProvider();
            using var deadline = new UpdateDownloadDeadline(TimeSpan.FromMinutes(10), clock);
            using var windowClosed = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, windowClosed.Token);
            var updater = NewUpdater(assetName);
            updater.ForceTriggerUpdateFromRelease(ReleaseWithAsset(assetName, $"http://127.0.0.1:{port}/stall.bin"));
            // The backend reports every body chunk, so bytes that arrive right after
            // the headers restart the wait instead of waiting for a 100 ms report.
            var backend = new UpdatumUpdateBackend(updater, UnexpectedInstall);
            var partialBodyRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = false;

            var download = backend.DownloadAndInstallAsync(
                () => completed = true,
                linked.Token,
                bytes =>
                {
                    deadline.ReportDownloadedBytes(bytes);
                    if (bytes >= StalledBodyBytes)
                        partialBodyRead.TrySetResult();
                });

            clock.Advance(TimeSpan.FromMinutes(9));
            Assert.False(deadline.Token.IsCancellationRequested);
            sendBody.TrySetResult();
            Assert.Same(partialBodyRead.Task, await Task.WhenAny(partialBodyRead.Task, download));

            // The body bytes restarted the wait, so the 18 total minutes do not cancel.
            clock.Advance(TimeSpan.FromMinutes(9));
            Assert.False(deadline.Token.IsCancellationRequested);
            if (closeWindow)
                windowClosed.Cancel();
            else
                clock.Advance(TimeSpan.FromMinutes(1));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            Assert.Equal(!closeWindow, deadline.Token.IsCancellationRequested);
            Assert.False(completed);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            sendBody.TrySetResult();
            released.TrySetResult();
            listener.Stop();
            await server;
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task CancelAfterTheLastRead_DeletesTheDownloadWithoutInstalling()
    {
        var assetName = $"openclaw-update-late-{Guid.NewGuid():N}.bin";
        var tempFile = Path.Combine(Path.GetTempPath(), assetName);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = ServeAsync(listener, completeBody: true, Task.CompletedTask);
        try
        {
            using var cancel = new CancellationTokenSource();
            var updater = NewUpdater(assetName);
            updater.ForceTriggerUpdateFromRelease(ReleaseWithAsset(assetName, $"http://127.0.0.1:{port}/late.bin"));
            // Updatum raises DownloadCompleted after the file is written and before
            // DownloadUpdateAsync returns, which is the late window a close can hit.
            var fileWasComplete = false;
            updater.DownloadCompleted += (_, asset) =>
            {
                fileWasComplete = File.Exists(asset.FilePath);
                cancel.Cancel();
            };
            var backend = new UpdatumUpdateBackend(updater, UnexpectedInstall);
            var completed = false;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                backend.DownloadAndInstallAsync(() => completed = true, cancel.Token));

            Assert.True(fileWasComplete);
            Assert.False(completed);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            listener.Stop();
            await server;
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task ProgressBeyondOneTimeout_ProgrammaticCloseStillHandsOffTheCompleteFileOnce()
    {
        var assetName = $"openclaw-update-slow-{Guid.NewGuid():N}.bin";
        var tempFile = Path.Combine(Path.GetTempPath(), assetName);
        var sendBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = ServeAsync(listener, completeBody: true, finish.Task, sendBody.Task);
        try
        {
            var clock = new ManualTimeProvider();
            using var deadline = new UpdateDownloadDeadline(TimeSpan.FromMinutes(10), clock);
            using var windowClosed = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, windowClosed.Token);
            var updater = NewUpdater(assetName);
            updater.ForceTriggerUpdateFromRelease(ReleaseWithAsset(assetName, $"http://127.0.0.1:{port}/slow.bin"));
            var handoffs = 0;
            var backend = new UpdatumUpdateBackend(updater, asset =>
            {
                Assert.True(windowClosed.IsCancellationRequested);
                Assert.Equal(tempFile, asset.FilePath);
                Assert.Equal(32, new FileInfo(asset.FilePath).Length);
                handoffs++;
                return Task.CompletedTask;
            });

            var download = backend.DownloadAndInstallAsync(windowClosed.Cancel, linked.Token, bytes =>
            {
                deadline.ReportDownloadedBytes(bytes);
                if (bytes >= StalledBodyBytes)
                    firstChunk.TrySetResult();
            });
            clock.Advance(TimeSpan.FromMinutes(9));
            sendBody.TrySetResult();
            Assert.Same(firstChunk.Task, await Task.WhenAny(firstChunk.Task, download));
            clock.Advance(TimeSpan.FromMinutes(9));
            Assert.False(linked.IsCancellationRequested);
            finish.TrySetResult();

            var attempt = await UpdateDownloadCancellation.FinishAsync(download, linked.Token);
            Assert.True(attempt.Installed);
            Assert.False(attempt.IndependentCancellation);
            Assert.Equal(1, handoffs);
        }
        finally
        {
            sendBody.TrySetResult();
            finish.TrySetResult();
            listener.Stop();
            await server;
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    private static Task UnexpectedInstall(UpdatumDownloadedAsset asset) =>
        throw new InvalidOperationException("Canceled download reached installer handoff.");

    private static UpdatumManager NewUpdater(string assetName) =>
        new("openclaw", "openclaw-windows-node")
        {
            AssetRegexPattern = assetName,
            AssetExtensionFilter = ".bin",
            EventSynchronizationContext = null,
        };

    private static Release ReleaseWithAsset(string assetName, string downloadUrl)
    {
        var now = DateTimeOffset.UtcNow;
        var asset = new ReleaseAsset(
            downloadUrl,
            1,
            "node",
            assetName,
            "update",
            "uploaded",
            "application/octet-stream",
            32,
            0,
            now,
            now,
            downloadUrl,
            new Author());
        return new Release(
            downloadUrl,
            downloadUrl,
            downloadUrl,
            downloadUrl,
            1,
            "node",
            "v0",
            "main",
            "stall",
            "",
            false,
            false,
            now,
            now,
            new Author(),
            downloadUrl,
            downloadUrl,
            new[] { asset });
    }

    // Body bytes the stalling server sends before it stops writing.
    private const int StalledBodyBytes = 16;

    private static async Task ServeAsync(TcpListener listener, bool completeBody, Task release, Task? sendBody = null)
    {
        TcpClient? client = null;
        try
        {
            client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var header = new byte[4096];
            var read = 0;
            while (read < 4 || !Encoding.ASCII.GetString(header, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var n = await stream.ReadAsync(header.AsMemory(read));
                if (n == 0)
                    return;
                read += n;
            }

            var payload = new byte[StalledBodyBytes];
            var length = completeBody ? 2 * payload.Length : 1_000_000;
            var prefix = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(prefix);
            if (sendBody is not null)
            {
                await stream.FlushAsync();
                await sendBody;
            }
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
            await release;
            if (completeBody)
                await stream.WriteAsync(payload);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            client?.Dispose();
        }
    }
}
