using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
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
using OpenClaw.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace OpenClaw.Shared.Tests;

[Collection(BoundedProcessWaitCollection.Name)]
public sealed class VoiceDownloadHttpProofTests : IAsyncLifetime
{
    // Force a real buffered write while the response remains open.
    private const int HeldBytes = 128 * 1024;
    private readonly ITestOutputHelper _output;

    public VoiceDownloadHttpProofTests(ITestOutputHelper output) => _output = output;
    // Hang guard for one event-driven step. It only absorbs scheduling delay.
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_VOICE_DOWNLOAD_STEP_TIMEOUT_SECONDS"), out var stepSeconds) && stepSeconds > 0
            ? TimeSpan.FromSeconds(stepSeconds)
            : TimeSpan.FromSeconds(30);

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
        AllowedAssetDownload.TestTransport?.Dispose();
        AllowedAssetDownload.TestTransport = null;
        WhisperModelManager.TestOnlyModel = null;
        PiperVoiceManager.TestOnlyVoice = null;
        SingleFlightDownload.TestOnlyCleanupHold = null;
        PiperVoiceManager.TestOnlyExtractorFileName = null;
        PiperVoiceManager.TestOnlyExtractionArchive = null;
        SingleFlightDownload.TestOnlyAfterCleanup = null;
        SingleFlightDownload.TestOnlyTimeProvider = null;
        KokoroModelManager.TestOnlyBytesWritten = null;
        try
        {
            await _server.DisposeAsync();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        finally
        {
            Gate.Release();
        }
    }

    [Fact]
    public async Task Whisper_CancelOnlyWaiter_RemovesTheTemporaryFile()
    {
        var payload = new byte[HeldBytes + 1];
        UseWhisper(payload);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldAfterPrefix(payload, HeldBytes, release);
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyAfterCleanup = cleaned;
        var download = manager.DownloadModelAsync("proof", progress, cts.Token);
        var tmp = Path.Combine(_root, "models", "proof.bin.tmp");
        var length = await WaitForPartialAsync(tmp, downloaded, 4);

        Assert.False(release.Task.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        await WaitUntilMissingAsync(tmp, cleaned.Task);
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin")));
        Trace($"whisper cancel partial {length} then removed");
        release.TrySetResult();
    }

    [Fact]
    public async Task Whisper_Deadline_RemovesThePartialFile()
    {
        var payload = new byte[HeldBytes + 1];
        UseWhisper(payload);
        var clock = new ManualTimeProvider();
        var deadlines = new List<TimeSpan>();
        clock.TimerScheduled += deadlines.Add;
        SingleFlightDownload.TestOnlyTimeProvider = clock;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extraWrite = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldAfterPrefix(payload, HeldBytes, release, extraWrite);
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var download = manager.DownloadModelAsync("proof", progress, cts.Token);
        var tmp = Path.Combine(_root, "models", "proof.bin.tmp");
        try
        {
            var length = await WaitForPartialAsync(tmp, downloaded, 4);
            Assert.False(cts.IsCancellationRequested);
            Assert.False(release.Task.IsCompleted);
            Assert.Equal(TimeSpan.FromMinutes(30), Assert.Single(deadlines));
            clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
            Assert.False(download.IsCompleted);
            clock.Advance(TimeSpan.FromTicks(1));
            var timeout = await Assert.ThrowsAsync<TimeoutException>(() => download.WaitAsync(StepTimeout));
            Assert.IsAssignableFrom<OperationCanceledException>(timeout.InnerException);
            Assert.False(cts.IsCancellationRequested);
            Assert.False(File.Exists(tmp));
            Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin")));
            Trace($"whisper deadline partial {length} caller-live then removed");
            release.TrySetResult();
            Assert.NotNull(await extraWrite.Task.WaitAsync(StepTimeout));
        }
        finally
        {
            SingleFlightDownload.TestOnlyTimeProvider = null;
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Whisper_CancelOneOfTwo_LetsTheOtherInstall()
    {
        var payload = Encoding.ASCII.GetBytes("whisper-shared");
        UseWhisper(payload);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, _, ct) =>
        {
            await WriteHeadersAsync(stream, payload.Length);
            await release.Task.WaitAsync(ct);
            await stream.WriteAsync(payload);
        };
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var canceled = manager.DownloadModelAsync("proof", progress: null, cts.Token);
        await _server.WaitForRequestAsync(canceled);
        var kept = manager.DownloadModelAsync("proof", progress: null, CancellationToken.None);
        cts.Cancel();
        release.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        await kept;
        Assert.Equal(1, _server.Requests);
        Assert.True(File.Exists(Path.Combine(_root, "models", "proof.bin")));
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));
        Trace("whisper shared install requests 1");
    }

    [Fact]
    public async Task Whisper_OversizedBody_DoesNotInstall()
    {
        var payload = Encoding.ASCII.GetBytes("whisper-size");
        UseWhisper(payload);
        var extra = new byte[payload.Length + 1];
        payload.CopyTo(extra, 0);
        _server.OnRequest = (stream, _, _) => WriteBodyAsync(stream, extra);
        var manager = new WhisperModelManager(_root, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.DownloadModelAsync("proof", progress: null, CancellationToken.None));

        Assert.Contains("pinned size", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin")));
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));
        Trace("whisper oversized rejected, no install and no temporary file");
    }

    [Fact]
    public async Task Whisper_ChunkedBodyPastPin_StopsBeforeEndOfStream()
    {
        UseWhisper([1, 2, 3, 4]);
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        var (progress, downloaded) = WhenDownloaded(4);
        _server.OnRequest = async (stream, _, ct) =>
        {
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\nabcd\r\n"u8.ToArray(), ct);
            await stream.FlushAsync(ct);
            await downloaded.WaitAsync(ct);
            await stream.WriteAsync("1\r\ne\r\n"u8.ToArray(), ct);
            await stream.FlushAsync(ct);
            // No terminating chunk: the manager must reject the overrun without waiting for EOF.
            await Task.Delay(Timeout.Infinite, ct);
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.DownloadModelAsync("proof", progress).WaitAsync(StepTimeout));
        Assert.Contains("pinned size", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));
        Assert.False(manager.IsModelDownloaded("proof"));
    }

    [Fact]
    public async Task Whisper_ExactSizeWrongHash_RejectsAndCleansUp()
    {
        UseWhisper([1, 2, 3, 4]);
        _server.OnRequest = (stream, _, _) => WriteBodyAsync(stream, [1, 2, 3, 5]);
        var manager = new WhisperModelManager(_root, NullLogger.Instance);

        await Assert.ThrowsAsync<System.Security.SecurityException>(() =>
            manager.DownloadModelAsync("proof").WaitAsync(StepTimeout));
        Assert.False(manager.IsModelDownloaded("proof"));
        Assert.False(File.Exists(Path.Combine(_root, "models", "proof.bin.tmp")));
    }

    [Fact]
    public async Task Whisper_RetryAfterCancel_Installs()
    {
        var payload = new byte[HeldBytes + 1];
        UseWhisper(payload);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, request, ct) =>
        {
            if (request == 1)
            {
                await WriteHeadersAsync(stream, payload.Length);
                await stream.WriteAsync(payload.AsMemory(0, HeldBytes));
                await stream.FlushAsync();
                await hold.Task.WaitAsync(ct);
                return;
            }

            await WriteBodyAsync(stream, payload);
        };
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyAfterCleanup = cleaned;
        var first = manager.DownloadModelAsync("proof", progress, cts.Token);
        var tmp = Path.Combine(_root, "models", "proof.bin.tmp");
        await WaitForPartialAsync(tmp, downloaded, 4);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await WaitUntilMissingAsync(tmp, cleaned.Task);
        Assert.Equal(1, _server.Requests);

        await manager.DownloadModelAsync("proof", progress: null, CancellationToken.None);
        Assert.Equal(2, _server.Requests);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(_root, "models", "proof.bin")));
        Trace("whisper retry installed on request 2");
    }

    [Fact]
    public async Task Whisper_CanceledRetry_DoesNotStartAnotherDownload()
    {
        var payload = new byte[HeldBytes + 1];
        UseWhisper(payload);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyCleanupHold = cleanup.Task;
        _server.OnRequest = async (stream, request, ct) =>
        {
            if (request == 1)
            {
                await WriteHeadersAsync(stream, payload.Length);
                await stream.WriteAsync(payload.AsMemory(0, HeldBytes));
                await stream.FlushAsync();
                await hold.Task.WaitAsync(ct);
                return;
            }

            await WriteBodyAsync(stream, payload);
        };
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var firstCaller = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var first = manager.DownloadModelAsync("proof", progress, firstCaller.Token);
        var tmp = Path.Combine(_root, "models", "proof.bin.tmp");
        try
        {
            await WaitForPartialAsync(tmp, downloaded, 4);
            firstCaller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            using var retryCaller = new CancellationTokenSource();
            var retry = manager.DownloadModelAsync("proof", progress: null, retryCaller.Token);
            retryCaller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(StepTimeout));
            Assert.Equal(1, _server.Requests);
            Assert.False(cleanup.Task.IsCompleted);

            SingleFlightDownload.TestOnlyCleanupHold = null;
            cleanup.TrySetResult();
            Assert.Equal(1, _server.Requests);
            await manager.DownloadModelAsync("proof", progress: null, CancellationToken.None);
            Assert.Equal(2, _server.Requests);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(_root, "models", "proof.bin")));
            Trace("whisper canceled retry stayed at 1 request, then request 2 installed");
        }
        finally
        {
            SingleFlightDownload.TestOnlyCleanupHold = null;
            cleanup.TrySetResult();
            hold.TrySetResult();
        }
    }

    [Fact]
    public async Task Whisper_LiveRetryAfterStop_StartsOnlyAfterCleanup()
    {
        var payload = new byte[HeldBytes + 1];
        UseWhisper(payload);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyBeforeStop = releaseStop.Task;
        SingleFlightDownload.TestOnlyStopEntered = entered;
        SingleFlightDownload.TestOnlyStoppingJoinObserved = () => sawJoin.TrySetResult();
        _server.OnRequest = async (stream, request, ct) =>
        {
            if (request == 1)
            {
                await WriteHeadersAsync(stream, payload.Length);
                await stream.WriteAsync(payload.AsMemory(0, HeldBytes));
                await stream.FlushAsync();
                await hold.Task.WaitAsync(ct);
                return;
            }

            await WriteBodyAsync(stream, payload);
        };
        var manager = new WhisperModelManager(_root, NullLogger.Instance);
        using var firstCaller = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var first = manager.DownloadModelAsync("proof", progress, firstCaller.Token);
        var tmp = Path.Combine(_root, "models", "proof.bin.tmp");
        try
        {
            await WaitForPartialAsync(tmp, downloaded, 4);
            var cancel = Task.Run(firstCaller.Cancel);
            await entered.Task.WaitAsync(StepTimeout);
            Assert.Equal(1, _server.Requests);
            var second = manager.DownloadModelAsync("proof", progress: null, CancellationToken.None);
            await sawJoin.Task.WaitAsync(StepTimeout);
            Assert.Equal(1, _server.Requests);
            Assert.False(second.IsCompleted);
            Trace("whisper live retry entered after stop, still 1 request");
            releaseStop.TrySetResult();
            await cancel.WaitAsync(StepTimeout);
            await second.WaitAsync(StepTimeout);
            Assert.Equal(2, _server.Requests);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(_root, "models", "proof.bin")));
            Trace("whisper live retry installed on request 2 after cleanup");
        }
        finally
        {
            releaseStop.TrySetResult();
            hold.TrySetResult();
            SingleFlightDownload.TestOnlyBeforeStop = null;
            SingleFlightDownload.TestOnlyStopEntered = null;
            SingleFlightDownload.TestOnlyStoppingJoinObserved = null;
        }
    }

    [Fact]
    public async Task Piper_CancelOnlyWaiter_RemovesTheTemporaryArchive()
    {
        var archive = new byte[HeldBytes + 1];
        UsePiper(archive);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldAfterPrefix(archive, HeldBytes, release);
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyAfterCleanup = cleaned;
        var download = manager.DownloadVoiceAsync("proof-voice", progress, cts.Token);
        var tmp = PiperTemp();
        var length = await WaitForPartialAsync(tmp, downloaded, 4);

        Assert.False(release.Task.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        await WaitUntilMissingAsync(tmp, cleaned.Task);
        Trace($"piper cancel partial {length} then removed");
        Assert.False(manager.IsVoiceDownloaded("proof-voice"));
        release.TrySetResult();
    }

    [Fact]
    public async Task Piper_Deadline_RemovesThePartialArchive()
    {
        var archive = new byte[HeldBytes + 1];
        UsePiper(archive);
        var clock = new ManualTimeProvider();
        var deadlines = new List<TimeSpan>();
        clock.TimerScheduled += deadlines.Add;
        SingleFlightDownload.TestOnlyTimeProvider = clock;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extraWrite = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldAfterPrefix(archive, HeldBytes, release, extraWrite);
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var download = manager.DownloadVoiceAsync("proof-voice", progress, cts.Token);
        var tmp = PiperTemp();
        try
        {
            var length = await WaitForPartialAsync(tmp, downloaded, 4);
            Assert.False(cts.IsCancellationRequested);
            Assert.False(release.Task.IsCompleted);
            Assert.Equal(TimeSpan.FromMinutes(10), Assert.Single(deadlines));
            clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(1));
            Assert.False(download.IsCompleted);
            clock.Advance(TimeSpan.FromTicks(1));
            var timeout = await Assert.ThrowsAsync<TimeoutException>(() => download.WaitAsync(StepTimeout));
            Assert.IsAssignableFrom<OperationCanceledException>(timeout.InnerException);
            Assert.False(cts.IsCancellationRequested);
            Assert.False(File.Exists(tmp));
            Assert.False(manager.IsVoiceDownloaded("proof-voice"));
            Trace($"piper deadline partial {length} caller-live then removed");
            release.TrySetResult();
            Assert.NotNull(await extraWrite.Task.WaitAsync(StepTimeout));
        }
        finally
        {
            SingleFlightDownload.TestOnlyTimeProvider = null;
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Piper_CancelOneOfTwo_LetsTheOtherInstall()
    {
        var archive = await CreateVoiceArchiveAsync();
        UsePiper(archive);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, _, ct) =>
        {
            await WriteHeadersAsync(stream, archive.Length);
            await release.Task.WaitAsync(ct);
            await stream.WriteAsync(archive);
        };
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var canceled = manager.DownloadVoiceAsync("proof-voice", progress: null, cts.Token);
        await _server.WaitForRequestAsync(canceled);
        var kept = manager.DownloadVoiceAsync("proof-voice", progress: null, CancellationToken.None);
        cts.Cancel();
        release.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        await kept;
        Assert.Equal(1, _server.Requests);
        Assert.True(manager.IsVoiceDownloaded("proof-voice"));
        Assert.False(File.Exists(PiperTemp()));
        Trace("piper shared install requests 1");
    }

    [Fact]
    public async Task Piper_OversizedBody_DoesNotInstall()
    {
        var archive = Encoding.ASCII.GetBytes("piper-size");
        UsePiper(archive);
        var extra = new byte[archive.Length + 1];
        archive.CopyTo(extra, 0);
        _server.OnRequest = (stream, _, _) => WriteBodyAsync(stream, extra);
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.DownloadVoiceAsync("proof-voice", progress: null, CancellationToken.None));

        Assert.Contains("pinned size", ex.Message, StringComparison.Ordinal);
        Assert.False(manager.IsVoiceDownloaded("proof-voice"));
        Assert.False(File.Exists(PiperOnnx()));
        Assert.False(File.Exists(PiperTemp()));
        Trace("piper oversized rejected, no install and no temporary archive");
    }

    [Fact]
    public async Task Piper_RetryAfterCancel_Installs()
    {
        var archive = await CreateVoiceArchiveAsync();
        UsePiper(archive);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnRequest = async (stream, request, ct) =>
        {
            if (request == 1)
            {
                await WriteHeadersAsync(stream, archive.Length);
                await stream.WriteAsync(archive.AsMemory(0, HeldBytes));
                await stream.FlushAsync();
                await hold.Task.WaitAsync(ct);
                return;
            }

            await WriteBodyAsync(stream, archive);
        };
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyAfterCleanup = cleaned;
        var first = manager.DownloadVoiceAsync("proof-voice", progress, cts.Token);
        var tmp = PiperTemp();
        await WaitForPartialAsync(tmp, downloaded, 4);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await WaitUntilMissingAsync(tmp, cleaned.Task);
        Assert.Equal(1, _server.Requests);

        await manager.DownloadVoiceAsync("proof-voice", progress: null, CancellationToken.None);
        Assert.Equal(2, _server.Requests);
        Assert.True(manager.IsVoiceDownloaded("proof-voice"));
        Trace("piper retry installed on request 2");
    }

    [Fact]
    public async Task Piper_CanceledRetry_DoesNotStartAnotherDownload()
    {
        var archive = await CreateVoiceArchiveAsync();
        UsePiper(archive);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyCleanupHold = cleanup.Task;
        _server.OnRequest = async (stream, request, ct) =>
        {
            if (request == 1)
            {
                await WriteHeadersAsync(stream, archive.Length);
                await stream.WriteAsync(archive.AsMemory(0, HeldBytes));
                await stream.FlushAsync();
                await hold.Task.WaitAsync(ct);
                return;
            }

            await WriteBodyAsync(stream, archive);
        };
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var firstCaller = new CancellationTokenSource();
        var (progress, downloaded) = WhenDownloaded(HeldBytes);
        var first = manager.DownloadVoiceAsync("proof-voice", progress, firstCaller.Token);
        var tmp = PiperTemp();
        try
        {
            await WaitForPartialAsync(tmp, downloaded, 4);
            firstCaller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            using var retryCaller = new CancellationTokenSource();
            var retry = manager.DownloadVoiceAsync("proof-voice", progress: null, retryCaller.Token);
            retryCaller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(StepTimeout));
            Assert.Equal(1, _server.Requests);
            Assert.False(cleanup.Task.IsCompleted);

            SingleFlightDownload.TestOnlyCleanupHold = null;
            cleanup.TrySetResult();
            Assert.Equal(1, _server.Requests);
            await manager.DownloadVoiceAsync("proof-voice", progress: null, CancellationToken.None);
            Assert.Equal(2, _server.Requests);
            Assert.True(manager.IsVoiceDownloaded("proof-voice"));
            Trace("piper canceled retry stayed at 1 request, then request 2 installed");
        }
        finally
        {
            SingleFlightDownload.TestOnlyCleanupHold = null;
            cleanup.TrySetResult();
            hold.TrySetResult();
        }
    }

    [Fact]
    public async Task Kokoro_CancelOnlyWaiter_LeavesTheTransferRunning()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extraWrite = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var measured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int continuedBytes = 100_000;
        _server.OnRequest = async (stream, _, ct) =>
        {
            await WriteHeadersAsync(stream, continuedBytes + 100_000);
            await stream.WriteAsync(new byte[] { 1, 2, 3, 4 }, ct);
            await stream.FlushAsync(ct);
            ready.TrySetResult();
            await callerDone.Task.WaitAsync(ct);
            try
            {
                await stream.WriteAsync(new byte[continuedBytes], ct);
                await stream.FlushAsync(ct);
                extraWrite.TrySetResult(null);
                await measured.Task.WaitAsync(ct);
            }
            catch (Exception ex)
            {
                extraWrite.TrySetResult(ex);
            }
        };
        var grew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        KokoroModelManager.TestOnlyBytesWritten = count =>
        {
            if (count >= 81_920)
                grew.TrySetResult();
        };
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyAfterCleanup = cleaned;
        var manager = new KokoroModelManager(_root, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        var download = manager.DownloadPackAsync("v1.1-en-zh", progress: null, cts.Token);
        try
        {
            await ready.Task.WaitAsync(StepTimeout);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            callerDone.TrySetResult();
            await grew.Task.WaitAsync(StepTimeout);
            var modelTmp = manager.GetModelPath("v1.1-en-zh") + ".tmp";
            var length = new FileInfo(modelTmp).Length;
            Assert.True(File.Exists(modelTmp));
            Assert.True(length >= 81_920);
            Trace($"kokoro model tmp {length} while the response was still open");
            measured.TrySetResult();
            await cleaned.Task.WaitAsync(StepTimeout);
        }
        finally
        {
            measured.TrySetResult();
            callerDone.TrySetResult();
            KokoroModelManager.TestOnlyBytesWritten = null;
        }
    }

    [Fact]
    public async Task Piper_CancelDuringExtraction_DoesNotStartASecondExtractor()
    {
        var archive = await CreateVoiceArchiveAsync();
        PiperVoiceManager.TestOnlyVoice = new PiperVoiceInfo(
            "proof-extract",
            "Proof",
            "en-US",
            "https://huggingface.co/proof/resolve/main/proof.tar.bz2",
            Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant())
        {
            ArchiveSizeBytes = archive.Length,
        };
        PiperVoiceManager.TestOnlyExtractorFileName = FindTestHost();
        PiperVoiceManager.TestOnlyExtractionArchive = "fixture-hold";
        _server.OnRequest = (stream, _, _) => WriteBodyAsync(stream, archive);
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        var pidDir = Path.Combine(_root, "models", "piper", "proof-extract");
        Directory.CreateDirectory(pidDir);
        var pidPath = Path.Combine(pidDir, "fixture.pid");
        var pidSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pidWatcher = new FileSystemWatcher(pidDir, "fixture.pid")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler onPid = (_, _) =>
        {
            try
            {
                if (int.TryParse(File.ReadAllText(pidPath).Trim(), out _))
                    pidSeen.TrySetResult();
            }
            catch (IOException)
            {
            }
        };
        pidWatcher.Created += onPid;
        pidWatcher.Changed += onPid;
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyAfterCleanup = cleaned;
        using var cts = new CancellationTokenSource();
        var download = manager.DownloadVoiceAsync("proof-extract", progress: null, cts.Token);
        var pid = 0;
        try
        {
            await pidSeen.Task.WaitAsync(StepTimeout);
            pid = int.Parse((await File.ReadAllTextAsync(pidPath)).Trim());
            Assert.True(IsProcessRunning(pid));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            Assert.True(IsProcessRunning(pid));
            Assert.Equal(1, _server.Requests);

            using var retryCaller = new CancellationTokenSource();
            var retry = manager.DownloadVoiceAsync("proof-extract", progress: null, retryCaller.Token);
            retryCaller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(StepTimeout));
            Assert.Equal(pid, int.Parse((await File.ReadAllTextAsync(pidPath)).Trim()));
            Assert.True(IsProcessRunning(pid));
            Assert.Equal(1, _server.Requests);
            Trace($"piper extractor {pid} still running, one request");
        }
        finally
        {
            pidWatcher.Created -= onPid;
            pidWatcher.Changed -= onPid;
            PiperVoiceManager.TestOnlyExtractorFileName = null;
            PiperVoiceManager.TestOnlyExtractionArchive = null;
            PiperVoiceManager.TestOnlyVoice = null;
            if (pid > 0)
            {
                KillProcess(pid);
                Assert.False(IsProcessRunning(pid));
                Trace($"piper extractor {pid} has exited");
            }

            await cleaned.Task.WaitAsync(StepTimeout);
            Assert.False(Directory.Exists(pidDir));
            Assert.False(File.Exists(Path.Combine(pidDir, "proof-extract.onnx")));
            Trace("piper install directory stayed removed");
        }
    }

    [Fact]
    public async Task Piper_DeleteInAnotherDirectory_IsNotBlockedByAnInFlightDownload()
    {
        var archive = await CreateVoiceArchiveAsync();
        UsePiper(archive);
        var otherRoot = Path.Combine(Path.GetTempPath(), "oc-piper-other-" + Guid.NewGuid().ToString("N"));
        var other = new PiperVoiceManager(otherRoot, NullLogger.Instance);
        var installed = other.GetVoiceDirectory("proof-voice");
        var packed = Path.Combine(_root, "voice-src", "proof-voice");
        foreach (var file in Directory.EnumerateFiles(packed, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(installed, Path.GetRelativePath(packed, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyAfterCleanup = cleaned;
        _server.OnRequest = (_, _, ct) => hold.Task.WaitAsync(ct);
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        using var caller = new CancellationTokenSource();
        var download = manager.DownloadVoiceAsync("proof-voice", cancellationToken: caller.Token);
        try
        {
            await _server.WaitForRequestAsync(download);
            Assert.Equal(1, _server.Requests);
            Assert.Throws<InvalidOperationException>(() => manager.DeleteVoice("proof-voice"));
            Assert.True(other.DeleteVoice("proof-voice"));
            Assert.False(Directory.Exists(installed));
            Trace("piper same-directory delete refused; other directory removed");
        }
        finally
        {
            caller.Cancel();
            try
            {
                await download.WaitAsync(StepTimeout);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                try
                {
                    await cleaned.Task.WaitAsync(StepTimeout);
                }
                finally
                {
                    hold.TrySetResult();
                    SingleFlightDownload.TestOnlyAfterCleanup = null;
                    if (Directory.Exists(otherRoot))
                        Directory.Delete(otherRoot, recursive: true);
                }
            }
        }
    }

    [Fact]
    public async Task Piper_DelayedKill_BoundsWaitButDefersCleanupAndRetryUntilExit()
    {
        var archive = await CreateVoiceArchiveAsync();
        UsePiper(archive);
        var scheduler = new BoundedProcessWaitTests.HeldTaskScheduler();
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        var directory = manager.GetVoiceDirectory("proof-voice");
        _server.OnRequest = (stream, _, _) => WriteBodyAsync(stream, archive);
        PiperVoiceManager.TestOnlyExtractorFileName = FindTestHost();
        PiperVoiceManager.TestOnlyExtractionArchive = "fixture-hold";
        PiperVoiceManager.TestOnlyExtractionTimeout = TimeSpan.FromSeconds(2);
        PiperVoiceManager.TestOnlyCleanupScheduler = scheduler;
        try
        {
            var first = manager.DownloadVoiceAsync("proof-voice");
            await scheduler.Queued.Task.WaitAsync(StepTimeout);
            var pid = await PiperVoiceExtractionTests.ReadFixturePidAsync(directory, StepTimeout);
            using var extractor = Process.GetProcessById(pid);
            _ = extractor.SafeHandle;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(StepTimeout));
            Assert.IsType<TimeoutException>(error.InnerException);
            Assert.False(extractor.HasExited);
            Assert.True(File.Exists(PiperTemp()));
            Assert.True(File.Exists(directory + ".installing"));
            Assert.False(manager.IsVoiceDownloaded("proof-voice"));
            Assert.Throws<InvalidOperationException>(() => manager.DeleteVoice("proof-voice"));

            PiperVoiceManager.TestOnlyExtractorFileName = null;
            PiperVoiceManager.TestOnlyExtractionArchive = null;
            PiperVoiceManager.TestOnlyExtractionTimeout = null;
            PiperVoiceManager.TestOnlyCleanupScheduler = null;
            var exitedAtRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _server.OnRequest = (stream, _, _) =>
            {
                exitedAtRequest.TrySetResult(extractor.HasExited);
                return WriteBodyAsync(stream, archive);
            };
            using var caller = new CancellationTokenSource();
            var canceled = manager.DownloadVoiceAsync("proof-voice", cancellationToken: caller.Token);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(StepTimeout));
            var retry = manager.DownloadVoiceAsync("proof-voice");
            Assert.Equal(1, _server.Requests);
            Assert.False(extractor.HasExited);
            Assert.False(retry.IsCompleted);
            Assert.True(File.Exists(Path.Combine(directory, "fixture.pid")));
            Assert.True(File.Exists(PiperTemp()));
            scheduler.RunQueuedTask();
            await retry.WaitAsync(StepTimeout);
            Assert.True(await exitedAtRequest.Task.WaitAsync(StepTimeout));
            Assert.True(extractor.HasExited);
            Assert.Equal(2, _server.Requests);
            Assert.True(manager.IsVoiceDownloaded("proof-voice"));
            Assert.False(File.Exists(Path.Combine(directory, "fixture.pid")));
            Trace("piper timeout returned with live extractor and marker; after exit request 2 installed");
        }
        finally
        {
            scheduler.RunQueuedTask();
            PiperVoiceManager.TestOnlyExtractionTimeout = null;
            PiperVoiceManager.TestOnlyCleanupScheduler = null;
        }
    }

    [Fact]
    public async Task Piper_LiveRetryAfterExtractorFault_StartsAFreshDownload()
    {
        var archive = await CreateVoiceArchiveAsync();
        PiperVoiceManager.TestOnlyVoice = new PiperVoiceInfo(
            "proof-fault",
            "Proof",
            "en-US",
            "https://huggingface.co/proof/resolve/main/proof.tar.bz2",
            Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant())
        {
            ArchiveSizeBytes = archive.Length,
        };
        PiperVoiceManager.TestOnlyExtractorFileName = FindTestHost();
        PiperVoiceManager.TestOnlyExtractionArchive = "fixture-hold";
        var sawJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleFlightDownload.TestOnlyStoppingJoinObserved = () => sawJoin.TrySetResult();
        _server.OnRequest = async (stream, request, ct) =>
        {
            if (request == 1)
            {
                await WriteBodyAsync(stream, archive);
                return;
            }

            await WriteBodyAsync(stream, archive);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        var manager = new PiperVoiceManager(_root, NullLogger.Instance);
        var pidDir = Path.Combine(_root, "models", "piper", "proof-fault");
        Directory.CreateDirectory(pidDir);
        var pidPath = Path.Combine(pidDir, "fixture.pid");
        var pidSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pidWatcher = new FileSystemWatcher(pidDir, "fixture.pid")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler onPid = (_, _) =>
        {
            try
            {
                if (int.TryParse(File.ReadAllText(pidPath).Trim(), out _))
                    pidSeen.TrySetResult();
            }
            catch (IOException)
            {
            }
        };
        pidWatcher.Created += onPid;
        pidWatcher.Changed += onPid;
        using var cts = new CancellationTokenSource();
        var download = manager.DownloadVoiceAsync("proof-fault", progress: null, cts.Token);
        var pid = 0;
        try
        {
            await pidSeen.Task.WaitAsync(StepTimeout);
            pid = int.Parse((await File.ReadAllTextAsync(pidPath)).Trim());
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            var retry = manager.DownloadVoiceAsync("proof-fault", progress: null, CancellationToken.None);
            await sawJoin.Task.WaitAsync(StepTimeout);
            Assert.Equal(1, _server.Requests);
            PiperVoiceManager.TestOnlyExtractionArchive = "fixture-exit";
            KillProcess(pid);
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => retry);
            Assert.Equal(2, _server.Requests);
            Trace("piper live retry after extractor fault started request 2");
        }
        finally
        {
            pidWatcher.Created -= onPid;
            pidWatcher.Changed -= onPid;
            if (pid > 0)
                KillProcess(pid);
            PiperVoiceManager.TestOnlyExtractorFileName = null;
            PiperVoiceManager.TestOnlyExtractionArchive = null;
            PiperVoiceManager.TestOnlyVoice = null;
            SingleFlightDownload.TestOnlyStoppingJoinObserved = null;
        }
    }

    private void HoldAfterPrefix(
        byte[] payload,
        int sent,
        TaskCompletionSource release,
        TaskCompletionSource<Exception?>? extraWrite = null)
    {
        _server.OnRequest = async (stream, _, ct) =>
        {
            await WriteHeadersAsync(stream, payload.Length);
            await stream.WriteAsync(payload.AsMemory(0, sent), ct);
            await stream.FlushAsync(ct);
            await release.Task.WaitAsync(ct);
            if (extraWrite is null)
                return;

            try
            {
                using var probeLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeLimit.CancelAfter(StepTimeout);
                var probe = new byte[256 * 1024];
                await stream.WriteAsync(probe, probeLimit.Token);
                await stream.FlushAsync(probeLimit.Token);
                extraWrite.TrySetResult(null);
            }
            catch (Exception ex)
            {
                extraWrite.TrySetResult(ex);
            }
        };
    }

    private static (IProgress<(long downloaded, long total)> Progress, Task Ready) WhenDownloaded(long minimumBytes)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<(long downloaded, long total)> progress = new Progress<(long downloaded, long total)>(value =>
        {
            if (value.downloaded >= minimumBytes)
                ready.TrySetResult();
        });
        return (progress, ready.Task);
    }

    private static async Task<long> WaitForPartialAsync(string path, Task downloaded, long minimumBytes)
    {
        await downloaded.WaitAsync(StepTimeout);
        var length = PartialLength(path);
        if (length < minimumBytes)
            throw new InvalidOperationException($"Partial file length was {length}, needed {minimumBytes}.");
        return length;
    }

    private static long PartialLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : -1;
        }
        catch (IOException)
        {
            return -1;
        }
    }

    private static async Task WaitUntilMissingAsync(string path, Task cleaned)
    {
        await cleaned.WaitAsync(StepTimeout);
        if (File.Exists(path))
            throw new InvalidOperationException($"Partial file was still present: {Path.GetFileName(path)}");
    }

    private void Trace(string line) => _output.WriteLine(line);

    private string PiperTemp() =>
        Path.Combine(_root, "models", "piper", "proof-voice", "proof-voice.tar.bz2.tmp");

    private string PiperOnnx() =>
        Path.Combine(_root, "models", "piper", "proof-voice", "proof-voice.onnx");

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void KillProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(StepTimeout);
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string FindTestHost()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null
            && !File.Exists(Path.Combine(current.FullName, "openclaw-windows-node.slnx")))
        {
            current = current.Parent;
        }

        if (current is null)
            throw new InvalidOperationException("Could not find the repository root.");

        var configuration = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyConfigurationAttribute>()?
            .Configuration;
        if (string.IsNullOrWhiteSpace(configuration))
            throw new InvalidOperationException("The test assembly has no configuration.");

        var executableName = OperatingSystem.IsWindows()
            ? "OpenClaw.Shared.TestHost.exe"
            : "OpenClaw.Shared.TestHost";
        var hostPath = Path.Combine(
            current.FullName,
            "tests",
            "OpenClaw.Shared.TestHost",
            "bin",
            configuration,
            "net10.0",
            executableName);
        if (!File.Exists(hostPath))
            throw new InvalidOperationException($"Process test host was not built: {hostPath}");
        return hostPath;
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
            Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant())
        {
            ArchiveSizeBytes = archive.Length,
        };
    }

    private async Task<byte[]> CreateVoiceArchiveAsync()
    {
        var source = Path.Combine(_root, "voice-src");
        var packed = Path.Combine(source, "proof-voice");
        Directory.CreateDirectory(Path.Combine(packed, "espeak-ng-data"));
        var model = new byte[HeldBytes * 2];
        new Random(42).NextBytes(model);
        File.WriteAllBytes(Path.Combine(packed, "proof-voice.onnx"), model);
        File.WriteAllText(Path.Combine(packed, "tokens.txt"), "a");
        File.WriteAllText(Path.Combine(packed, "espeak-ng-data", "phontab"), "b");
        var archivePath = Path.Combine(_root, "voice.tar.bz2");
        var startInfo = new ProcessStartInfo
        {
            FileName = "tar",
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-cjf");
        startInfo.ArgumentList.Add(archivePath);
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(source);
        startInfo.ArgumentList.Add("proof-voice");
        // BoundedProcessWait owns tar, including after this wait returns, so a
        // delayed kill worker can still terminate it. Do not dispose it here.
        var tar = Process.Start(startInfo) ?? throw new InvalidOperationException("tar did not start.");
        var result = await BoundedProcessWait.WaitAsync(tar, StepTimeout);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"tar exited {result.ExitCode}: {result.StandardError}");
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
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = new();
        private readonly List<Task> _handlers = new();
        private readonly object _connectionLock = new();
        private readonly TaskCompletionSource _firstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _acceptLoop;
        private int _requests;
        public Func<Stream, int, CancellationToken, Task> OnRequest { get; set; } = (_, _, _) => Task.CompletedTask;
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
            _acceptLoop = AcceptLoopAsync();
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

        public async Task WaitForRequestAsync(params Task[] downloads)
        {
            var request = _firstRequest.Task;
            var finished = await Task.WhenAny(request, Task.WhenAll(downloads)).WaitAsync(StepTimeout);
            if (!request.IsCompleted)
                await finished;
            await request.WaitAsync(StepTimeout);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            TcpClient[] clients;
            Task[] handlers;
            lock (_connectionLock)
            {
                clients = _clients.ToArray();
                handlers = _handlers.ToArray();
            }

            foreach (var client in clients)
                client.Close();

            if (_acceptLoop is not null)
                handlers = handlers.Append(_acceptLoop).ToArray();
            await Task.WhenAll(handlers).WaitAsync(StepTimeout);

            if (_certificate.GetRSAPrivateKey() is RSACng key)
            {
                key.Key.Delete();
                key.Dispose();
            }

            _certificate.Dispose();
            _stop.Dispose();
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
                catch (Exception) when (_stop.IsCancellationRequested)
                {
                    return;
                }

                var handler = HandleAsync(client);
                lock (_connectionLock)
                {
                    _clients.Add(client);
                    _handlers.Add(handler);
                }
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
                        var n = await ssl.ReadAsync(buffer.AsMemory(read), _stop.Token);
                        if (n == 0)
                            return;
                        read += n;
                        if (read == buffer.Length)
                            return;
                    }

                    var request = Interlocked.Increment(ref _requests);
                    if (request == 1)
                        _firstRequest.TrySetResult();
                    await OnRequest(ssl, request, _stop.Token);
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }
}
