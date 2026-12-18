// Owns the helper's request loop: one hello, one correlated result per request, at most one
// generation at a time, and a monotonic per-request deadline that does not trust cancellation.
//
// Usage:
//   var host = new HelperHost(engine, input, output, new HelperOptions(generationEnabled, limits), TimeProvider.System);
//   int exitCode = await host.RunAsync();   // returns after the owner closes stdin
//
// Lifetime contract for the Gateway owner:
// - "timeout" means the outcome is unknown. Cancellation was requested, but the single-generation
//   gate stays held until the native operation settles, so later generations report "busy".
//   The owner may terminate the helper process to end work it no longer wants.
// - Closing stdin requests cancellation, waits briefly for in-flight result writes, then exits.
//   Process exit, not cooperative cancellation, ends any native work still running.
using System.Text.Json.Nodes;

namespace OpenClaw.WindowsAi.Helper.Protocol;

internal sealed record HelperOptions(bool GenerationEnabled, HelperLimits Limits);

internal sealed class HelperHost
{
    public const int ExitOk = 0;
    public const int ExitOutputClosed = 2;

    private readonly IHelperEngine _engine;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly HelperOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _shutdownSync = new();
    private Task? _shutdownCallbacks;
    private readonly object _gate = new();
    private string? _activeId;
    private Task _activeGeneration = Task.CompletedTask;

    public HelperHost(IHelperEngine engine, TextReader input, TextWriter output, HelperOptions options, TimeProvider time)
    {
        _engine = engine;
        _input = input;
        _output = output;
        _options = options;
        _time = time;
    }

    public Guid BootId { get; } = Guid.NewGuid();

    /// <summary>Completes when the current generation's native work settles and the gate is released.</summary>
    internal Task WhenGenerationSettledAsync()
    {
        lock (_gate)
            return _activeId is null ? Task.CompletedTask : _activeGeneration;
    }

    public async Task<int> RunAsync()
    {
        if (!await WriteAsync(HelperProtocol.Hello(BootId, _options.GenerationEnabled, _options.Limits)).ConfigureAwait(false))
            return ExitOutputClosed;

        var reader = new BoundedLineReader(_input, _options.Limits.MaxRequestChars);
        var exitCode = ExitOk;
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(_shutdown.Token).ConfigureAwait(false);
                if (line.Kind == LineKind.EndOfStream)
                    break;
                if (line.Kind == LineKind.TooLong)
                {
                    await WriteAsync(Error(null, null, HelperOutcome.InvalidRequest, "request_too_large")).ConfigureAwait(false);
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(line.Text))
                    await HandleAsync(line.Text).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            exitCode = ExitOutputClosed;
        }

        var shutdownCallbacks = RequestShutdown();
        await DrainAsync(shutdownCallbacks).ConfigureAwait(false);
        return exitCode;
    }

    private async Task HandleAsync(string line)
    {
        var request = HelperProtocol.Parse(line, _options.Limits);
        if (request.Error is { } error)
        {
            await WriteAsync(Error(request.Id, request.Op, error.Outcome, error.Detail)).ConfigureAwait(false);
            return;
        }

        if (request.Op == HelperProtocol.OpStatus)
        {
            bool busy;
            lock (_gate)
                busy = _activeId is not null;
            await WriteAsync(HelperProtocol.Status(request.Id!, _engine.GetStatus(), _options.GenerationEnabled, busy)).ConfigureAwait(false);
            return;
        }

        await StartGenerationAsync(request.Id!, request.Generation!, request.Deadline!.Value).ConfigureAwait(false);
    }

    private async Task StartGenerationAsync(string id, GenerationRequest request, TimeSpan deadline)
    {
        if (!_options.GenerationEnabled)
        {
            await WriteAsync(Error(id, HelperProtocol.OpGenerate, HelperOutcome.GenerationDisabled,
                HelperProtocol.GateExecutionProviderAcquisitionUngated)).ConfigureAwait(false);
            return;
        }

        bool duplicate;
        lock (_gate)
        {
            if (_activeId is null)
            {
                _activeId = id;
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                _activeGeneration = RunGenerationAsync(id, request, deadline, cancellation);
                return;
            }
            duplicate = _activeId == id;
        }

        await WriteAsync(!duplicate
            ? Error(id, HelperProtocol.OpGenerate, HelperOutcome.Busy, null)
            : Error(id, HelperProtocol.OpGenerate, HelperOutcome.InvalidRequest, "duplicate_in_flight_id")).ConfigureAwait(false);
    }

    private async Task RunGenerationAsync(string id, GenerationRequest request, TimeSpan deadline, CancellationTokenSource cancellation)
    {
        // Leave the admission lock; the read loop keeps serving status and busy replies.
        await Task.Yield();

        Task<EngineGenerationResult> work;
        Task cancellationCallbacks = Task.CompletedTask;
        using (var timerCancellation = new CancellationTokenSource())
        {
            // Arm the deadline before dispatch: native activation and model creation can block the
            // calling thread before any Task exists. Dispatch runs on an owned dedicated worker so a
            // blocking engine cannot hold this coordinator; synchronous throws fault the work task.
            var timer = Task.Delay(deadline, _time, timerCancellation.Token);
            work = Task.Factory.StartNew(
                () => _engine.GenerateAsync(request, cancellation.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            var first = await Task.WhenAny(work, timer).ConfigureAwait(false);
            if (first == work)
            {
                timerCancellation.Cancel();
                await WriteAsync(await CompleteAsync(id, work).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else
            {
                cancellationCallbacks = RequestCancellation(cancellation);
                var timeout = HelperProtocol.Result(id, HelperProtocol.OpGenerate, HelperOutcome.Timeout);
                timeout["cancellationRequested"] = true;
                timeout["settled"] = false;
                await WriteAsync(timeout).ConfigureAwait(false);
            }
        }

        // Keep the gate until native work and the cancellation callbacks it registered settle, even
        // when the engine ignores cancellation or a callback blocks.
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The terminal outcome was already reported; this wait only observes settlement.
        }
        finally
        {
            await cancellationCallbacks.ConfigureAwait(false);
            cancellation.Dispose();
            lock (_gate)
                _activeId = null;
        }
    }

    /// <summary>
    /// Marks the source canceled synchronously and runs its callbacks off the caller, so a blocking
    /// callback cannot delay deadline publication or the shutdown drain. Callback failures are
    /// observed and reported to diagnostics by HRESULT only.
    /// </summary>
    private static Task RequestCancellation(CancellationTokenSource source) => ObserveCallbacksAsync(source.CancelAsync());

    // Single-shot: a repeated CancelAsync returns a completed task while the first callbacks still run.
    private Task RequestShutdown()
    {
        lock (_shutdownSync)
            return _shutdownCallbacks ??= RequestCancellation(_shutdown);
    }

    private static async Task ObserveCallbacksAsync(Task callbacks)
    {
        try
        {
            await callbacks.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"cancellation callback failed: 0x{ex.HResult:X8}");
        }
    }

    private async Task<JsonObject> CompleteAsync(string id, Task<EngineGenerationResult> work)
    {
        try
        {
            return HelperProtocol.Generation(id, await work.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return Error(id, HelperProtocol.OpGenerate, HelperOutcome.ShuttingDown, null);
        }
        catch (Exception ex)
        {
            var failed = HelperProtocol.Result(id, HelperProtocol.OpGenerate, HelperOutcome.Failed);
            HelperProtocol.AddFailure(failed, ex.HResult, "engine_exception");
            return failed;
        }
    }

    private async Task DrainAsync(Task shutdownCallbacks)
    {
        Task active;
        lock (_gate)
            active = _activeId is null ? Task.CompletedTask : _activeGeneration;
        try
        {
            await Task.WhenAll(active, shutdownCallbacks).WaitAsync(_options.Limits.ShutdownDrain, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Process exit ends native work or callbacks that ignored cancellation.
        }
    }

    private async Task<bool> WriteAsync(JsonObject message)
    {
        var line = message.ToJsonString();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _output.WriteLineAsync(line).ConfigureAwait(false);
            await _output.FlushAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The owner closed stdout; nobody can observe further results. Request shutdown without
            // waiting for callbacks while holding the write lock; RunAsync's drain observes them.
            _ = RequestShutdown();
            return false;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static JsonObject Error(string? id, string? op, string outcome, string? detail)
    {
        var result = HelperProtocol.Result(id, op, outcome);
        HelperProtocol.AddFailure(result, null, detail);
        return result;
    }
}
