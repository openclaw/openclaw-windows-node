// In-memory stdio and engine doubles for driving HelperHost deterministically.
//
// Usage:
//   var harness = HelperHarness.Start(generationEnabled: true);
//   harness.Send("""{"v":1,"id":"s","op":"status"}""");
//   JsonObject reply = await harness.NextAsync();
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using OpenClaw.TestSupport;
using OpenClaw.WindowsAi.Helper.Protocol;

namespace OpenClaw.WindowsAi.Helper.Tests;

internal sealed class HelperHarness
{
    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private HelperHarness(ChannelTextReader input, LineCapture output, FakeEngine engine, ManualTimeProvider clock, HelperHost host)
    {
        Input = input;
        Output = output;
        Engine = engine;
        Clock = clock;
        Host = host;
        Run = host.RunAsync();
    }

    public ChannelTextReader Input { get; }
    public LineCapture Output { get; }
    public FakeEngine Engine { get; }
    public ManualTimeProvider Clock { get; }
    public HelperHost Host { get; }
    public Task<int> Run { get; }

    public static HelperHarness Start(bool generationEnabled = true, HelperLimits? limits = null, TextWriter? output = null)
    {
        var clock = new ManualTimeProvider();
        var input = new ChannelTextReader();
        var capture = new LineCapture(output);
        var engine = new FakeEngine();
        var host = new HelperHost(engine, input, capture, new HelperOptions(generationEnabled, limits ?? HelperLimits.Default), clock);
        return new HelperHarness(input, capture, engine, clock, host);
    }

    public static async Task<HelperHarness> StartPastHelloAsync(bool generationEnabled = true, HelperLimits? limits = null)
    {
        var harness = Start(generationEnabled, limits);
        Assert.Equal("hello", (string?)(await harness.NextAsync())["type"]);
        return harness;
    }

    public void Send(string line) => Input.Write(line + "\n");

    public async Task<JsonObject> NextAsync()
    {
        var line = await Output.Lines.ReadAsync().AsTask().WaitAsync(HangGuard);
        return JsonNode.Parse(line)!.AsObject();
    }

    public async Task<int> CloseAsync()
    {
        Input.Complete();
        return await Run.WaitAsync(HangGuard);
    }
}

/// <summary>A TextReader fed by the test; ReadAsync waits for written chunks or completion.</summary>
internal sealed class ChannelTextReader : TextReader
{
    private readonly Channel<string> _chunks = Channel.CreateUnbounded<string>();
    private string _current = string.Empty;
    private int _offset;

    public void Write(string chunk) => _chunks.Writer.TryWrite(chunk);

    public void Complete() => _chunks.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        while (_offset == _current.Length)
        {
            if (!await _chunks.Reader.WaitToReadAsync(cancellationToken))
                return 0;
            if (_chunks.Reader.TryRead(out var next))
            {
                _current = next;
                _offset = 0;
            }
        }

        var count = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }
}

/// <summary>Captures each protocol line; an optional inner writer can inject write failures.</summary>
internal sealed class LineCapture(TextWriter? failure) : TextWriter
{
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

    public ChannelReader<string> Lines => _lines.Reader;

    public override Encoding Encoding => Encoding.UTF8;

    public override Task WriteLineAsync(string? value)
    {
        if (failure is not null)
            return failure.WriteLineAsync(value);
        _lines.Writer.TryWrite(value ?? string.Empty);
        return Task.CompletedTask;
    }

    public override Task FlushAsync() => Task.CompletedTask;
}

internal sealed class ThrowingWriter : TextWriter
{
    public override Encoding Encoding => Encoding.UTF8;

    public override Task WriteLineAsync(string? value) => throw new IOException("pipe closed");
}

/// <summary>Engine double whose generations complete only when the test settles them.</summary>
internal sealed class FakeEngine : IHelperEngine
{
    private readonly Channel<FakeGeneration> _started = Channel.CreateUnbounded<FakeGeneration>();
    private int _statusCalls;
    private int _generateCalls;

    public int StatusCalls => Volatile.Read(ref _statusCalls);
    public int GenerateCalls => Volatile.Read(ref _generateCalls);
    public bool HonorCancellation { get; set; }

    /// <summary>Models native activation that blocks the caller before any task is returned.</summary>
    public bool BlockSynchronously { get; set; }

    /// <summary>Models a native cancel call that blocks inside its cancellation callback.</summary>
    public bool BlockCancellationCallback { get; set; }

    public EngineStatus GetStatus()
    {
        Interlocked.Increment(ref _statusCalls);
        return new EngineStatus(
            "arm64",
            true,
            new PackagePresence(PackagePresence.Present),
            new PackagePresence(PackagePresence.Missing, unchecked((int)0x80670016)),
            EngineStatus.ModelNotLoaded);
    }

    public Task<EngineGenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _generateCalls);
        var generation = new FakeGeneration(request, cancellationToken);
        cancellationToken.Register(() => generation.CancellationObserved.TrySetResult());
        if (BlockCancellationCallback)
        {
            cancellationToken.Register(() =>
            {
                generation.CancellationCallbackEntered.TrySetResult();
                if (!generation.CancellationCallbackReleased.Wait(HelperHarness.HangGuard))
                    throw new TimeoutException("The blocking cancellation callback was never released.");
            });
        }
        if (HonorCancellation)
            cancellationToken.Register(() => generation.Completion.TrySetCanceled(cancellationToken));
        _started.Writer.TryWrite(generation);
        if (BlockSynchronously && !generation.Unblocked.Wait(HelperHarness.HangGuard))
            throw new TimeoutException("The blocking engine double was never released.");
        return generation.Completion.Task;
    }

    public async Task<FakeGeneration> NextStartedAsync() =>
        await _started.Reader.ReadAsync().AsTask().WaitAsync(HelperHarness.HangGuard);
}

internal sealed record FakeGeneration(GenerationRequest Request, CancellationToken Token)
{
    public TaskCompletionSource<EngineGenerationResult> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ManualResetEventSlim Unblocked { get; } = new(false);

    public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource CancellationCallbackEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ManualResetEventSlim CancellationCallbackReleased { get; } = new(false);
}
