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

    [Fact]
    public async Task AlphaPromptNotesShowOnlyTheOfferedReleaseWhenUpdatumAgreesOnTheWinner()
    {
        using var environment = new EnvironmentScope("OPENCLAW_UPDATE_CHANNEL", "alpha");
        var id = Guid.NewGuid().ToString("N");
        var manager = new UpdatumManager("openclaw", "openclaw-windows-node")
        {
            AssetRegexPattern = $"openclaw-notes-{id}",
            AssetExtensionFilter = ".zip",
        };
        var offered = ReleaseWithAsset("v2026.11.12-alpha.1", $"openclaw-notes-{id}-1.zip",
            "https://example.invalid/1.zip", $"{UpdateReleasePolicy.OrdinaryMarker}\nNotes for 2026.11.12-alpha.1",
            prerelease: true);
        var older = ReleaseWithAsset("v2026.11.4-alpha.2", $"openclaw-notes-{id}-2.zip",
            "https://example.invalid/2.zip", $"{UpdateReleasePolicy.OrdinaryMarker}\nNotes for 2026.11.4-alpha.2",
            prerelease: true);
        // The state an alpha check leaves behind: Updatum's own winner (the first entry ahead)
        // is the same release Companion picks, and the older compatible alpha is still listed.
        SetUpdatumList(manager, nameof(UpdatumManager.Releases), [offered, older]);
        SetUpdatumList(manager, nameof(UpdatumManager.ReleasesAhead), [offered, older]);
        var backend = new UpdatumUpdateBackend(manager);

        var outcome = await UpdateCheckPipeline.CheckAsync(new CheckedBackend(backend), "2026.11.3");

        Assert.True(outcome.UpdateFound);
        Assert.Equal("v2026.11.12-alpha.1", outcome.SelectedRelease?.TagName);
        var notes = backend.GetChangelog();
        Assert.NotNull(notes);
        Assert.Contains("Notes for 2026.11.12-alpha.1", notes);
        Assert.DoesNotContain("Notes for 2026.11.4-alpha.2", notes);
    }

    [Theory(Timeout = 20000)]
    [InlineData("alpha", true)]
    [InlineData("stable", false)]
    public async Task ProductionCheck_RequestsTheReleaseListOnlyForAlpha(string channel, bool alpha)
    {
        // Goes through UpdatumUpdateBackend.CheckForUpdatesAsync, the production entry point,
        // with Updatum's GitHub client pointed at a loopback server, so dropping the channel
        // options from the check changes which GitHub endpoint is requested.
        using var environment = new EnvironmentScope("OPENCLAW_UPDATE_CHANNEL", channel);
        var originalPageSize = UpdatumManager.GitHubApiOptions.PageSize;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requestedPath = ServeJsonOnceAsync(listener, "[]");
        var manager = new UpdatumManager("openclaw", "openclaw-windows-node")
        {
            // Start from the opposite of each expected value.
            FetchOnlyLatestRelease = alpha,
            AllowPreReleases = !alpha,
        };
        typeof(UpdatumManager)
            .GetField("<GithubClient>k__BackingField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(manager, new GitHubClient(
                new Octokit.ProductHeaderValue("openclaw-tray-tests"),
                new Uri($"http://127.0.0.1:{port}/")));

        try
        {
            try
            {
                await new UpdatumUpdateBackend(manager).CheckForUpdatesAsync();
            }
            catch (Exception)
            {
                // The loopback reply is not a release; only the requested endpoint matters.
            }

            var path = await requestedPath;
            Assert.Contains("/repos/openclaw/openclaw-windows-node/releases", path);
            if (alpha)
            {
                Assert.DoesNotContain("/releases/latest", path);
                Assert.Contains("per_page=100", path);
            }
            else
            {
                Assert.EndsWith("/releases/latest", path);
            }
        }
        finally
        {
            listener.Stop();
            UpdatumManager.GitHubApiOptions.PageSize = originalPageSize;
        }
    }

    /// <summary>Answers one request with a JSON body and returns the path that was requested.</summary>
    private static async Task<string> ServeJsonOnceAsync(TcpListener listener, string json)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var header = new byte[8192];
        var read = 0;
        while (!Encoding.ASCII.GetString(header, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var n = await stream.ReadAsync(header.AsMemory(read));
            if (n == 0)
                break;
            read += n;
        }

        var requestLine = Encoding.ASCII.GetString(header, 0, read).Split("\r\n", 2)[0];
        var body = Encoding.UTF8.GetBytes(json);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(body);
        await stream.FlushAsync();
        return requestLine.Split(' ')[1];
    }

    private static void SetUpdatumList(UpdatumManager manager, string property, IReadOnlyList<Release> releases) =>
        typeof(UpdatumManager).GetProperty(property)!.SetValue(manager, releases);

    /// <summary>A backend whose check already ran and found an update, without reaching GitHub.</summary>
    private sealed class CheckedBackend(UpdatumUpdateBackend backend) : IUpdateCheckBoundary
    {
        public Task<bool> CheckForUpdatesAsync() => Task.FromResult(true);
        public UpdateReleaseCandidate? GetSelectedRelease() => backend.GetSelectedRelease();
        public IEnumerable<UpdateReleaseCandidate> GetReleaseCandidates() => backend.GetReleaseCandidates();
    }

    private static Release ReleaseWithAsset(string tag, string assetName, string downloadUrl,
        string body = UpdateReleasePolicy.SecurityMarker, bool prerelease = false)
    {
        var now = DateTimeOffset.UtcNow;
        var asset = new ReleaseAsset(
            downloadUrl, 1, "node", assetName, "update", "uploaded",
            "application/octet-stream", 32, 0, now, now, downloadUrl, new Author());
        return new Release(
            downloadUrl, downloadUrl, downloadUrl, downloadUrl, 1, "node", tag, "main", tag,
            body, false, prerelease, now, now, new Author(),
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
