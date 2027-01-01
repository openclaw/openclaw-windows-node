using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Toolkit.Uwp.Notifications;
using OpenClaw.Shared;

namespace OpenClawTray.Services;

internal sealed class ActivationRouter : IAsyncDisposable
{
    private const int ForwardAttemptCount = 5;
    private static readonly TimeSpan ForwardRetryDelay = TimeSpan.FromMilliseconds(100);
    private readonly string _protocolScheme;
    private readonly string _pipeName;
    private const string MigrationShutdownMessage = "OpenClaw.Migration.Shutdown.v1";
    private readonly Action? _migrationShutdown;
    private readonly object _lifecycleGate = new();
    private readonly object _dispatchGate = new();
    private readonly HashSet<DispatchOperation> _pendingDispatches = new();
    private readonly CancellationTokenSource _dispatchLifetimeCts = new();
    private CancellationTokenSource? _listenerCts;
    private Task? _listenerTask;
    private Task? _listenerReadyTask;
    private Task? _stopTask;
    private bool _acceptingDispatches = true;

    private sealed class DispatchOperation(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task<bool>? Task { get; set; }
    }

    /// <summary>
    /// Test seam that runs after the listener creates a pipe instance and before it accepts a client.
    /// Clients can connect in that window, so tests use it to hold the accept open.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforeAcceptForTest { get; init; }

    public ActivationRouter(string protocolScheme, string pipeName, Action? migrationShutdown = null)
    {
        _protocolScheme = protocolScheme;
        _pipeName = pipeName;
        _migrationShutdown = migrationShutdown;
    }

    public ActivationPlan PlanLaunch(LaunchActivationInput input)
    {
        var candidate = ResolveLaunchCandidate(input);
        return candidate == null ? new ActivationPlan.Ignore() : PlanFromUri(candidate);
    }

    internal Task<bool> CheckOrdinaryStartupUpdateAsync(LaunchActivationInput input, Func<Task<bool>> check) =>
        PlanLaunch(input) is ActivationPlan.Dispatch { Route: ActivationRoute.CompleteAiSetup { Handle: not null } }
            ? Task.FromResult(true)
            : check();

    [SupportedOSPlatform("windows")]
    public async Task<bool> ForwardLaunchToPrimaryAsync(
        LaunchActivationInput input,
        CancellationToken cancellationToken)
    {
        var candidate = ResolveLaunchCandidate(input);

        if (candidate == null)
            return false;

        for (var attempt = 1; attempt <= ForwardAttemptCount; attempt++)
        {
            if (await ForwardToPrimaryAsync(candidate, cancellationToken).ConfigureAwait(false))
                return true;

            if (attempt < ForwardAttemptCount)
                await Task.Delay(ForwardRetryDelay, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private string? ResolveLaunchCandidate(LaunchActivationInput input)
    {
        if (input.SetupShownDuringStartup)
            return null;

        if (!string.IsNullOrEmpty(input.ProtocolUri))
            return input.ProtocolUri;

        if (input.CommandLineArguments.Count > 1 && IsDeepLinkArg(input.CommandLineArguments[1]))
            return input.CommandLineArguments[1];

        if (SetupDashboardHandoff.IsHandoffArgument(input.PostSetupLaunch))
            return $"{_protocolScheme}://{SetupDashboardHandoff.Route}?handle={Uri.EscapeDataString(
                SetupDashboardHandoff.ParseHandle(input.PostSetupLaunch) ?? "invalid")}";

        if (GetPostSetupLaunchPath(input.PostSetupLaunch) is { } path)
            return $"{_protocolScheme}://{path}";

        return IsNoArgumentLaunch(input) ? $"{_protocolScheme}://hub" : null;
    }

    internal static string? GetPostSetupLaunchPath(string? target) => target?.ToLowerInvariant() switch
    {
        "chat" => "chat",
        "settings" => "settings",
        "connection" => "commandcenter",
        _ => null,
    };

    private static bool IsNoArgumentLaunch(LaunchActivationInput input) =>
        input.Kind == LaunchActivationKind.Launch &&
        string.IsNullOrEmpty(input.ProtocolUri) &&
        input.CommandLineArguments.Count <= 1 &&
        string.IsNullOrEmpty(input.PostSetupLaunch);

    public ActivationPlan PlanToast(string? argument)
    {
        var arguments = ToastArguments.Parse(argument);
        var action = arguments.TryGetValue("action", out var actionValue) ? actionValue : null;
        var route = ToastActivationRouter.PlanRoute(
            action,
            key => arguments.TryGetValue(key, out var value) ? value : null);
        return route == null ? new ActivationPlan.Ignore() : new ActivationPlan.Dispatch(route);
    }

    public Task<bool> DispatchPlanAsync(
        ActivationPlan plan,
        IActivationPlanSink sink,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sink);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lifecycleGate)
        {
            if (!_acceptingDispatches)
                return Task.FromResult(false);

            var operation = new DispatchOperation(
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _dispatchLifetimeCts.Token));
            lock (_dispatchGate)
            {
                _pendingDispatches.Add(operation);
            }

            operation.Task = DispatchPlanTrackedAsync(plan, sink, operation);
            return operation.Task;
        }
    }

    private async Task<bool> DispatchPlanTrackedAsync(
        ActivationPlan plan,
        IActivationPlanSink sink,
        DispatchOperation operation)
    {
        try
        {
            return await DispatchPlanCoreAsync(
                plan,
                sink,
                operation.Cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            operation.Cancellation.Dispose();
            lock (_dispatchGate)
            {
                _pendingDispatches.Remove(operation);
            }
        }
    }

    private static async Task<bool> DispatchPlanCoreAsync(
        ActivationPlan plan,
        IActivationPlanSink sink,
        CancellationToken cancellationToken)
    {
        switch (plan)
        {
            case ActivationPlan.Dispatch dispatch:
                await sink.DispatchAsync(dispatch.Route, cancellationToken).ConfigureAwait(false);
                return true;

            case ActivationPlan.Confirm confirm:
                var confirmed = await sink.ConfirmAsync(confirm.Prompt, cancellationToken).ConfigureAwait(false);
                if (!confirmed)
                {
                    Logger.Warn($"Rejected unconfirmed deep link action: {confirm.Prompt.RedactedInput}");
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                await sink.DispatchAsync(confirm.Route, cancellationToken).ConfigureAwait(false);
                return true;

            default:
                return false;
        }
    }

    public Task StartForwardedActivationListenerAsync(IActivationPlanSink sink, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sink);

        Task readyTask;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(!_acceptingDispatches, this);
            if (_listenerTask != null)
            {
                readyTask = _listenerReadyTask ?? Task.CompletedTask;
            }
            else
            {
                if (cancellationToken.IsCancellationRequested)
                    return Task.FromCanceled(cancellationToken);

                _listenerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var token = _listenerCts.Token;
                var listenerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _listenerReadyTask = listenerReady.Task;
                readyTask = listenerReady.Task;
                _listenerTask = Task.Run(() => RunListenerLoopAsync(sink, listenerReady, token), CancellationToken.None);
            }
        }

        return readyTask.WaitAsync(cancellationToken);
    }

    private async Task RunListenerLoopAsync(
        IActivationPlanSink sink,
        TaskCompletionSource listenerReady,
        CancellationToken token)
    {
        try
        {
            await RunListenerLoopCoreAsync(sink, listenerReady, token).ConfigureAwait(false);
        }
        finally
        {
            if (token.IsCancellationRequested)
                listenerReady.TrySetCanceled(token);
            else
                listenerReady.TrySetResult();
        }
    }

    private async Task RunListenerLoopCoreAsync(
        IActivationPlanSink sink,
        TaskCompletionSource listenerReady,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    inBufferSize: DeepLinkSecurityPolicy.MaxIpcMessageBytes,
                    outBufferSize: 0);
                token.ThrowIfCancellationRequested();
                listenerReady.TrySetResult();
                if (BeforeAcceptForTest is { } beforeAccept)
                    await beforeAccept(token);
                await pipe.WaitForConnectionAsync(token);
                var uri = await ReadIpcPayloadAsync(pipe, token);
                if (uri == MigrationShutdownMessage)
                {
                    // This is not a URI route. Only the preview Inno host supplies a
                    // callback, which revalidates protected consent before graceful exit.
                    if (_migrationShutdown is null)
                        Logger.Warn("Migration shutdown is not enabled for this host.");
                    else
                        _migrationShutdown();
                    continue;
                }
                if (!string.IsNullOrEmpty(uri))
                {
                    Logger.Info($"Received deep link via IPC: {DeepLinkSecurityPolicy.RedactForLog(uri)}");
                    var plan = PlanFromUri(uri);
                    _ = ObserveForwardedDispatchAsync(
                        DispatchPlanAsync(plan, sink, token),
                        token);
                }
            }
            catch (OperationCanceledException)
            {
                Logger.Info("Deep link server stopping (canceled)");
                break; // Normal shutdown
            }
            catch (InvalidDataException ex)
            {
                if (!token.IsCancellationRequested)
                    Logger.Warn($"Rejected deep link IPC payload: {ex.Message}");
            }
            catch (TimeoutException ex)
            {
                if (!token.IsCancellationRequested)
                    Logger.Warn($"Rejected deep link IPC payload: {ex.Message}");
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    Logger.Warn($"Deep link server error: {ex.Message}");
                    // Unblock startup if the initial pipe bind fails; the loop keeps retrying in the background.
                    listenerReady.TrySetResult();
                    try { await Task.Delay(1000, token); }
                    catch (OperationCanceledException) { break; } // Expected: server cancelled, exit loop.
                    catch (Exception delayEx)
                    {
                        // Defensive: keep the loop resilient even if future code adds awaits that throw other types.
                        Logger.Debug($"ActivationRouter: Deep link server delay failed: {delayEx.GetType().Name}: {delayEx.Message}");
                        break;
                    }
                }

            }
        }
    }

    private static async Task ObserveForwardedDispatchAsync(
        Task dispatchTask,
        CancellationToken cancellationToken)
    {
        try
        {
            await dispatchTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal listener shutdown.
        }
        catch (Exception ex)
        {
            Logger.Error($"ActivationRouter: forwarded activation dispatch failed: {ex.Message}");
        }
    }

    // Connect and write. A receiver that is not listening fails fast so the caller can offer a manual close.
    private static readonly TimeSpan MigrationShutdownRequestTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Bounds the listening receiver accepting and reading a migration shutdown request; allows for a
    /// loaded older app. Tests shorten it to prove a timed-out request is withdrawn.
    /// </summary>
    internal TimeSpan MigrationShutdownReceiveTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Test seam that runs after the sender writes a migration shutdown request.</summary>
    internal Action? AfterMigrationShutdownWrittenForTest { get; init; }

    // Bounds withdrawing a timed-out request: cancel attempts while the drain ends (about 0.5 s at most).
    private const int DrainCancelAttempts = 20;
    private static readonly TimeSpan DrainCancelRetryDelay = TimeSpan.FromMilliseconds(25);

    [SupportedOSPlatform("windows")]
    public async Task<bool> RequestMigrationShutdownAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MigrationShutdownRequestTimeout);
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(MigrationShutdownMessage), timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            AfterMigrationShutdownWrittenForTest?.Invoke();
            // A client can connect before the receiver accepts. Closing before the receiver reads
            // makes its accept fail with ERROR_NO_DATA and silently drops the request.
            timeout.CancelAfter(MigrationShutdownReceiveTimeout);
            await WaitForReceiverToReadAsync(pipe, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Logger.Warn($"Migration shutdown request unavailable: {exception.Message}");
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task WaitForReceiverToReadAsync(PipeStream pipe, CancellationToken cancellationToken)
    {
        // WaitForPipeDrain blocks until the receiver reads, so give it its own thread and bound it.
        var drain = Task.Factory.StartNew(
            pipe.WaitForPipeDrain,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        try
        {
            await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancel the blocked drain and let it end, so disposing the pipe really closes it before the
            // caller sees the manual-close result. A receiver that has not accepted yet then drops the
            // request. Cancel again in case the drain had not yet entered its flush.
            for (var attempt = 0; attempt < DrainCancelAttempts && !drain.IsCompleted; attempt++)
            {
                CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero);
                await Task.WhenAny(drain, Task.Delay(DrainCancelRetryDelay, CancellationToken.None)).ConfigureAwait(false);
            }
            if (drain.IsCompletedSuccessfully)
                return; // The receiver read the request just as the budget ran out.
            _ = drain.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeHandle handle, IntPtr overlapped);

    [SupportedOSPlatform("windows")]
    public async Task<bool> ForwardToPrimaryAsync(string uri, CancellationToken cancellationToken)
    {
        try
        {
            if (!DeepLinkSecurityPolicy.IsIpcPayloadWithinLimit(uri))
            {
                Logger.Warn($"Rejected oversized deep link before IPC forwarding: {DeepLinkSecurityPolicy.RedactForLog(uri)}");
                return false;
            }

            if (DeepLinkParser.ParseDeepLink(uri, _protocolScheme) == null)
            {
                Logger.Warn($"Rejected invalid deep link before IPC forwarding: {DeepLinkSecurityPolicy.RedactForLog(uri)}");
                return false;
            }

            var payload = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetBytes(uri);
            using var pipe = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(1000, cancellationToken).ConfigureAwait(false);
            await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
            pipe.WaitForPipeDrain();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to forward deep link: {ex.Message}");
            return false;
        }
    }

    public Task StopAsync()
    {
        TaskCompletionSource completion;
        Task stopTask;
        lock (_lifecycleGate)
        {
            if (_stopTask != null)
                return _stopTask;

            _acceptingDispatches = false;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = completion.Task;
            stopTask = _stopTask;
        }

        _ = CompleteStopAsync(completion);
        return stopTask;
    }

    private async Task CompleteStopAsync(TaskCompletionSource completion)
    {
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task StopCoreAsync()
    {
        CancellationTokenSource? listenerCts;
        Task? listenerTask;
        lock (_lifecycleGate)
        {
            listenerCts = _listenerCts;
            listenerTask = _listenerTask;
        }

        try { _dispatchLifetimeCts.Cancel(); }
        catch (Exception ex) { Logger.Warn($"Shutdown: activation dispatch cancel failed: {ex.Message}"); }

        if (listenerCts != null)
        {
            try { listenerCts.Cancel(); }
            catch (Exception ex) { Logger.Warn($"Shutdown: deep link cancel failed: {ex.Message}"); }
        }

        if (listenerTask != null)
        {
            try { await listenerTask.ConfigureAwait(false); }
            catch (Exception ex) { Logger.Warn($"Shutdown: deep link server task failed to stop: {ex.Message}"); }
        }

        Task[] pendingDispatches;
        lock (_dispatchGate)
        {
            pendingDispatches = new Task[_pendingDispatches.Count];
            var index = 0;
            foreach (var operation in _pendingDispatches)
                pendingDispatches[index++] = operation.Task!;
        }

        if (pendingDispatches.Length > 0)
        {
            try { await Task.WhenAll(pendingDispatches).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_dispatchLifetimeCts.IsCancellationRequested)
            {
                // Expected: stop cancels every admitted dispatch before draining it.
            }
            catch (Exception ex) { Logger.Warn($"Shutdown: activation dispatch failed to stop: {ex.Message}"); }
        }

        lock (_lifecycleGate)
        {
            listenerCts?.Dispose();
            _listenerCts = null;
            _listenerTask = null;
            _listenerReadyTask = null;
        }
        _dispatchLifetimeCts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private ActivationPlan PlanFromUri(string uri)
    {
        var result = DeepLinkParser.ParseDeepLink(uri, _protocolScheme);
        if (result == null)
        {
            var redacted = DeepLinkSecurityPolicy.RedactForLog(uri);
            Logger.Warn($"Rejected invalid deep link: {redacted}");
            return new ActivationPlan.Ignore();
        }

        if (string.Equals(result.Path, SetupDashboardHandoff.Route, StringComparison.OrdinalIgnoreCase))
            return new ActivationPlan.Dispatch(new ActivationRoute.CompleteAiSetup(
                SetupDashboardHandoff.ParseHandle(result.Parameters.GetValueOrDefault("handle"))));

        var route = DeepLinkHandler.PlanRoute(uri, _protocolScheme);
        if (route == null)
            return new ActivationPlan.Ignore();

        if (!DeepLinkSecurityPolicy.RequiresConfirmation(result))
            return new ActivationPlan.Dispatch(route);

        var prompt = new ActivationConfirmation(
            DeepLinkSecurityPolicy.GetActionDisplayName(result),
            DeepLinkSecurityPolicy.RedactForLog(uri));
        return new ActivationPlan.Confirm(route, prompt);
    }

    private bool IsDeepLinkArg(string arg) => DeepLinkParser.ParseDeepLink(arg, _protocolScheme) != null;

    private static async Task<string?> ReadIpcPayloadAsync(Stream stream, CancellationToken appToken)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(appToken);
        readCts.CancelAfter(DeepLinkSecurityPolicy.IpcReadTimeout);

        var scratch = new byte[1024];
        var payload = new byte[DeepLinkSecurityPolicy.MaxIpcMessageBytes + 1];
        var totalBytes = 0;

        try
        {
            while (true)
            {
                var remaining = payload.Length - totalBytes;
                if (remaining <= 0)
                    throw new InvalidDataException("payload exceeds maximum size");

                var read = await stream.ReadAsync(
                    scratch.AsMemory(0, Math.Min(scratch.Length, remaining)),
                    readCts.Token);
                if (read == 0)
                    break;

                scratch.AsSpan(0, read).CopyTo(payload.AsSpan(totalBytes));
                totalBytes += read;
                if (totalBytes > DeepLinkSecurityPolicy.MaxIpcMessageBytes)
                    throw new InvalidDataException("payload exceeds maximum size");
            }
        }
        catch (OperationCanceledException) when (!appToken.IsCancellationRequested)
        {
            throw new TimeoutException("timed out while reading payload");
        }

        if (totalBytes == 0)
            return null;

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(payload, 0, totalBytes)
                .TrimEnd('\r', '\n');
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("payload is not valid UTF-8", ex);
        }
    }
}
