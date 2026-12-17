using System.Net;
using System.Net.Sockets;
using System.Text;
using Octokit;
using OpenClaw.TestSupport;
using OpenClawTray.Services;
using Updatum;

namespace OpenClaw.Tray.Tests;

// Environment and Updatum's GitHub API options are process-global.
[Collection(OpenClawTrayDataDirEnvironmentCollection.Name)]
public sealed class UpdatumUpdateBackendTests
{
    [Fact(Timeout = 20000)]
    public async Task ApprovedReleaseIsWhatUpdatumDownloadsAfterACheckReplacedTheSelection()
    {
        var id = Guid.NewGuid().ToString("N");
        var approvedAsset = $"openclaw-approved-{id}-a.bin";
        var laterAsset = $"openclaw-approved-{id}-b.bin";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requestedPath = ServeOnceAsync(listener);
        var manager = new UpdatumManager("openclaw", "openclaw-windows-node")
        {
            AssetRegexPattern = $"openclaw-approved-{id}-[ab]",
            AssetExtensionFilter = ".bin",
        };
        UpdatumDownloadedAsset? installed = null;
        var backend = new UpdateBackendLoader(() => new UpdatumUpdateBackend(manager, asset =>
        {
            installed = asset;
            return Task.CompletedTask;
        })).Load()!;

        try
        {
            manager.ForceTriggerUpdateFromRelease(
                ReleaseWithAsset("v2026.11.4", approvedAsset, $"http://127.0.0.1:{port}/a.bin"));
            var approved = backend.GetSelectedRelease()!;
            // A check that finishes while the prompt is open replaces Updatum's selection.
            manager.ForceTriggerUpdateFromRelease(
                ReleaseWithAsset("v2026.11.5", laterAsset, $"http://127.0.0.1:{port}/b.bin"));
            Assert.Equal("v2026.11.5", backend.GetSelectedRelease()?.TagName);

            var completed = false;
            Assert.True(await backend.DownloadAndInstallAsync(approved, () => completed = true));

            Assert.Equal("/a.bin", await requestedPath);
            Assert.True(completed);
            Assert.NotNull(installed);
            Assert.Equal(approvedAsset, Path.GetFileName(installed.FilePath));
        }
        finally
        {
            listener.Stop();
            foreach (var name in new[] { approvedAsset, laterAsset })
            {
                var path = Path.Combine(Path.GetTempPath(), name);
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData("alpha", true)]
    [InlineData("stable", false)]
    [InlineData(null, false)]
    public void ChannelOptions_ReadPrereleasesAndAFullPageOnlyForAlpha(string? channel, bool alpha)
    {
        using var environment = new EnvironmentScope("OPENCLAW_UPDATE_CHANNEL", channel);
        var originalPageSize = UpdatumManager.GitHubApiOptions.PageSize;
        UpdatumManager.GitHubApiOptions.PageSize = 30;
        try
        {
            // Start from the opposite of each expected value, so every option must be set.
            var manager = new UpdatumManager("openclaw", "openclaw-windows-node")
            {
                FetchOnlyLatestRelease = alpha,
                AllowPreReleases = !alpha,
            };

            new UpdatumUpdateBackend(manager).ApplyChannelOptions();

            Assert.Equal(!alpha, manager.FetchOnlyLatestRelease);
            Assert.Equal(alpha, manager.AllowPreReleases);
            Assert.Equal(alpha ? 100 : 30, UpdatumManager.GitHubApiOptions.PageSize);
        }
        finally
        {
            UpdatumManager.GitHubApiOptions.PageSize = originalPageSize;
        }
    }

    private static Release ReleaseWithAsset(string tag, string assetName, string downloadUrl)
    {
        var now = DateTimeOffset.UtcNow;
        var asset = new ReleaseAsset(
            downloadUrl, 1, "node", assetName, "update", "uploaded",
            "application/octet-stream", 32, 0, now, now, downloadUrl, new Author());
        return new Release(
            downloadUrl, downloadUrl, downloadUrl, downloadUrl, 1, "node", tag, "main", tag,
            UpdateReleasePolicy.SecurityMarker, false, false, now, now, new Author(),
            downloadUrl, downloadUrl, new[] { asset });
    }

    /// <summary>Serves one 32-byte download and returns the path that was requested.</summary>
    private static async Task<string> ServeOnceAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var header = new byte[4096];
        var read = 0;
        while (!Encoding.ASCII.GetString(header, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var n = await stream.ReadAsync(header.AsMemory(read));
            if (n == 0)
                break;
            read += n;
        }

        var requestLine = Encoding.ASCII.GetString(header, 0, read).Split("\r\n", 2)[0];
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 32\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(new byte[32]);
        await stream.FlushAsync();
        return requestLine.Split(' ')[1];
    }
}
