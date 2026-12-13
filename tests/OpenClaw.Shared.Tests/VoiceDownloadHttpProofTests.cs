using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared;
using OpenClaw.Shared.Audio;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class VoiceDownloadHttpProofTests : IAsyncLifetime
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly AssetHttpsServer _server = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oc-voice-proof-" + Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync()
    {
        await Gate.WaitAsync();
        Directory.CreateDirectory(_root);
        await _server.StartAsync();
        AllowedAssetDownload.TestTransport = _server.CreateHandler();
    }

    public async Task DisposeAsync()
    {
        AllowedAssetDownload.TestTransport = null;
        WhisperModelManager.TestOnlyModel = null;
        PiperVoiceManager.TestOnlyVoice = null;
        await _server.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
        Gate.Release();
    }

    [Fact]
    public async Task Whisper_CancelOnlyWaiter_RemovesTheTemporaryFile()
    {
        var payload = Encoding.ASCII.GetBytes("whisper-held");
        UseWhisper(payload);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, _) =>
        {
            await WriteHeadersAsync(stream, payload.Length);
            await stream.WriteAsync(payload.AsMemory(0, 4));
            await release.Task;
            await stream.WriteAsync(payload.AsMemory(4));
        };
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var download = manager.DownloadModelAsync("proof", progress: null, cts.Token);
        await _server.WaitForRequestAsync();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin")));
        release.TrySetResult();
    }

    [Fact]
    public async Task Whisper_CancelOneOfTwo_LetsTheOtherInstall()
    {
        var payload = Encoding.ASCII.GetBytes("whisper-shared");
        UseWhisper(payload);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, _) =>
        {
            await WriteHeadersAsync(stream, payload.Length);
            await release.Task;
            await stream.WriteAsync(payload);
        };
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var canceled = manager.DownloadModelAsync("proof", progress: null, cts.Token);
        await _server.WaitForRequestAsync();
        var kept = manager.DownloadModelAsync("proof", progress: null, CancellationToken.None);
        cts.Cancel();
        release.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        await kept;
        Assert.Equal(1, _server.Requests);
        Assert.True(File.Exists(Path.Combine(_root, "models", "proof.bin")));
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));
    }

    [Fact]
    public async Task Whisper_OversizedBody_DoesNotInstall()
    {
        var payload = Encoding.ASCII.GetBytes("whisper-size");
        UseWhisper(payload);
        var extra = new byte[payload.Length + 1];
        payload.CopyTo(extra, 0);
        _server.OnRequest = (stream, _) => WriteBodyAsync(stream, extra);
        var manager = new WhisperModelManager(_root, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.DownloadModelAsync("proof", progress: null, CancellationToken.None));

        Assert.Contains("pinned size", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin")));
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));
    }

    [Fact]
    public async Task Whisper_RetryAfterCancel_Installs()
    {
        var payload = Encoding.ASCII.GetBytes("whisper-retry");
        UseWhisper(payload);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, request) =>
        {
            if (request == 1)
            {
                await WriteHeadersAsync(stream, payload.Length);
                await stream.WriteAsync(payload.AsMemory(0, 4));
                await hold.Task;
                return;
            }

            await WriteBodyAsync(stream, payload);
        };
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var first = manager.DownloadModelAsync("proof", progress: null, cts.Token);
        await _server.WaitForRequestAsync();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));

        await manager.DownloadModelAsync("proof", progress: null, CancellationToken.None);
        Assert.Equal(2, _server.Requests);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(_root, "models", "proof.bin")));
    }

    [Fact]
    public async Task Piper_CancelOnlyWaiter_RemovesTheTemporaryArchive()
    {
        var archive = Encoding.ASCII.GetBytes("piper-held-archive");
        UsePiper(archive);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, _) =>
        {
            await WriteHeadersAsync(stream, archive.Length);
            await stream.WriteAsync(archive.AsMemory(0, 4));
            await release.Task;
        };
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var download = manager.DownloadVoiceAsync("proof-voice", progress: null, cts.Token);
        await _server.WaitForRequestAsync();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.False(File.Exists(Path.Combine(_root, "models", "piper", "proof-voice", "proof-voice.tar.bz2.tmp")));
        release.TrySetResult();
    }

    [Fact]
    public async Task Piper_OversizedBody_DoesNotInstall()
    {
        var archive = Encoding.ASCII.GetBytes("piper-size");
        UsePiper(archive);
        var extra = new byte[archive.Length + 1];
        archive.CopyTo(extra, 0);
        _server.OnRequest = (stream, _) => WriteBodyAsync(stream, extra);
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.DownloadVoiceAsync("proof-voice", progress: null, CancellationToken.None));

        Assert.Contains("pinned size", ex.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "voices", "proof-voice", "espeak-ng-data")));
    }

    [Fact]
    public async Task Piper_RetryAfterCancel_Installs()
    {
        var archive = CreateVoiceArchive();
        UsePiper(archive);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, request) =>
        {
            if (request == 1)
            {
                await WriteHeadersAsync(stream, archive.Length);
                await stream.WriteAsync(archive.AsMemory(0, 4));
                await hold.Task;
                return;
            }

            await WriteBodyAsync(stream, archive);
        };
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var first = manager.DownloadVoiceAsync("proof-voice", progress: null, cts.Token);
        await _server.WaitForRequestAsync();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        await manager.DownloadVoiceAsync("proof-voice", progress: null, CancellationToken.None);
        Assert.Equal(2, _server.Requests);
        Assert.True(manager.IsVoiceDownloaded("proof-voice"));
    }

    [Fact]
    public async Task Kokoro_CancelOnlyWaiter_LeavesTheTransferRunning()
    {
        var stillOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, _) =>
        {
            await WriteHeadersAsync(stream, 32);
            await stream.WriteAsync(new byte[] { 1, 2, 3, 4 });
            await stillOpen.Task;
            try
            {
                await stream.WriteAsync(new byte[] { 5 });
                await stream.FlushAsync();
            }
            catch (Exception ex)
            {
                stillOpen.TrySetException(ex);
            }
        };
        var manager = new KokoroModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var download = manager.DownloadPackAsync("v1.1-en-zh", progress: null, cts.Token);
        await _server.WaitForRequestAsync();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        await Task.Delay(200);
        stillOpen.TrySetResult();
        Assert.False(stillOpen.Task.IsFaulted);
    }

    private void UseWhisper(byte[] payload)
    {
        WhisperModelManager.TestOnlyModel = new WhisperModelInfo(
            "proof.bin",
            "proof",
            payload.Length,
            "https://huggingface.co/proof/resolve/main/proof.bin",
            Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant());
    }

    private void UsePiper(byte[] archive)
    {
        PiperVoiceManager.TestOnlyVoice = new PiperVoiceInfo(
            "proof-voice",
            "Proof",
            "en-US",
            "https://huggingface.co/proof/resolve/main/proof.tar.bz2",
            Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant(),
            archive.Length);
    }

    private byte[] CreateVoiceArchive()
    {
        var source = Path.Combine(_root, "voice-src");
        var packed = Path.Combine(source, "proof-voice");
        Directory.CreateDirectory(Path.Combine(packed, "espeak-ng-data"));
        File.WriteAllBytes(Path.Combine(packed, "proof-voice.onnx"), new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(packed, "tokens.txt"), "a");
        File.WriteAllText(Path.Combine(packed, "espeak-ng-data", "phontab"), "b");
        var archivePath = Path.Combine(_root, "voice.tar.bz2");
        using var tar = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "tar.exe",
            ArgumentList = { "-a", "-c", "-f", archivePath, "-C", source, "proof-voice" },
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("tar.exe did not start.");
        tar.WaitForExit();
        if (tar.ExitCode != 0)
            throw new InvalidOperationException($"tar.exe exited {tar.ExitCode}.");
        return File.ReadAllBytes(archivePath);
    }

    private static async Task WriteHeadersAsync(Stream stream, int length)
    {
        var header = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Length: {length}\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(header);
        await stream.FlushAsync();
    }

    private static async Task WriteBodyAsync(Stream stream, byte[] body)
    {
        await WriteHeadersAsync(stream, body.Length);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private sealed class AssetHttpsServer : IAsyncDisposable
    {
        private readonly X509Certificate2 _certificate;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly TaskCompletionSource _firstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;
        public Func<Stream, int, Task> OnRequest { get; set; } = (_, _) => Task.CompletedTask;
        public int Requests => Volatile.Read(ref _requests);

        public AssetHttpsServer()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=huggingface.co", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("huggingface.co");
            request.CertificateExtensions.Add(san.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
            var pfx = created.Export(X509ContentType.Pfx, "proof");
            _certificate = X509CertificateLoader.LoadPkcs12(pfx, "proof", X509KeyStorageFlags.PersistKeySet);
        }

        public Task StartAsync()
        {
            _listener.Start();
            _ = AcceptLoopAsync();
            return Task.CompletedTask;
        }

        public SocketsHttpHandler CreateHandler()
        {
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await socket.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                },
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                },
            };
        }

        public Task WaitForRequestAsync() => _firstRequest.Task;

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            if (_certificate.GetRSAPrivateKey() is RSACng key)
            {
                key.Key.Delete();
                key.Dispose();
            }
            _certificate.Dispose();
            await Task.CompletedTask;
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }

                _ = HandleAsync(client);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            await using (var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
            {
                try
                {
                    await ssl.AuthenticateAsServerAsync(_certificate);
                    var buffer = new byte[1024];
                    var read = 0;
                    while (read < 4 || Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal) == false)
                    {
                        var n = await ssl.ReadAsync(buffer.AsMemory(read));
                        if (n == 0)
                            return;
                        read += n;
                    }

                    var request = Interlocked.Increment(ref _requests);
                    if (request == 1)
                        _firstRequest.TrySetResult();
                    await OnRequest(ssl, request);
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }
}
