using System.Text;
using System.Text.Json;
using OpenClaw.Connection.LocalAi;
using OpenClaw.SetupEngine;
using OpenClaw.Shared;

namespace OpenClawTray.Services;

internal sealed record LocalAiGatewayConfigurationSnapshot(JsonElement Config, string Hash, object? Owner = null);

/// <summary>A coherent read and a conditional merge, never a read followed by an unguarded CLI write.</summary>
internal interface ILocalAiGatewayAtomicConfigurationTransport
{
    Task<LocalAiGatewayConfigurationSnapshot> CaptureAsync(CancellationToken ct);
    Task ApplyAsync(LocalAiGatewayConfigurationSnapshot expected, JsonElement patch, CancellationToken ct,
        IReadOnlyList<string>? replacePaths = null);
    /// <summary>Reports, without writing, whether the Gateway model schema accepts effort metadata.</summary>
    Task<bool> SupportsEffortMetadataAsync(CancellationToken ct);
}

/// <summary>
/// Borrows an authenticated setup transport. Published callers must borrow from
/// GatewayConnectionManager; staged callers retain NativeGatewaySetupConnection ownership.
/// </summary>
internal sealed class LocalAiGatewayRpcConfigurationTransport : ILocalAiGatewayAtomicConfigurationTransport
{
    private const int MaximumConfigBytes = 1024 * 1024;
    // Publishing the provider replies after the Gateway hot-reloads it, which can exceed 15 s
    // (same bound as GatewayFileAccessPolicySync's config writes). Withdrawals keep the
    // shorter bound so shutdown teardown stays bounded.
    private const int PublicationTimeoutMs = 60_000;
    private const int RequestTimeoutMs = 15_000;
    private readonly IGatewayAiSetupTransport _transport;
    private readonly GatewayAiSetupRoute _owner;
    private readonly long _generation;
    public string? LastConfirmedHash { get; private set; }
    public Action? BeforeMutationDispatch { get; set; }
    internal TimeSpan CancelledPublicationDrain { get; set; } = TimeSpan.FromMilliseconds(RequestTimeoutMs);
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    public LocalAiGatewayRpcConfigurationTransport(
        NativeLocalAiGatewayTarget target, IGatewayAiSetupTransport transport)
    {
        ArgumentNullException.ThrowIfNull(target);
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        target.RequireCurrent(transport.Route);
        _owner = target.Route;
        _generation = transport.Generation;
        RequireOwner();
    }

    public async Task<LocalAiGatewayConfigurationSnapshot> CaptureAsync(CancellationToken ct)
    {
        RequireOwner();
        var response = await _transport.RequestAsync("config.get", new { }, 15_000, ct).ConfigureAwait(false);
        RequireOwner();
        if (response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("hash", out var hash) ||
            hash.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(hash.GetString()) ||
            hash.GetString()!.Length > 512 ||
            !response.TryGetProperty("config", out var config) ||
            config.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(config.GetRawText()) > MaximumConfigBytes ||
            response.TryGetProperty("valid", out var valid) && valid.ValueKind != JsonValueKind.True)
            throw new InvalidDataException("The Gateway did not return a valid, versioned configuration snapshot.");
        return new(config.Clone(), hash.GetString()!, this);
    }

    public async Task ApplyAsync(LocalAiGatewayConfigurationSnapshot expected, JsonElement patch, CancellationToken ct,
        IReadOnlyList<string>? replacePaths = null)
    {
        LastConfirmedHash = null;
        ArgumentNullException.ThrowIfNull(expected);
        RequireOwner();
        if (!ReferenceEquals(expected.Owner, this) || patch.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(patch.GetRawText()) > MaximumConfigBytes)
            throw new InvalidOperationException("The Local AI configuration change does not belong to this Gateway snapshot.");
        var replacements = replacePaths?.ToArray() ?? [];
        if (replacements.Length > 1 ||
            replacements.Any(path => path != LocalAiGatewayProviderDefinition.ProviderModelsPath))
            throw new InvalidOperationException("Only the owned llamacpp model array may be replaced.");
        ct.ThrowIfCancellationRequested();
        object parameters = replacements.Length == 0
            ? new { raw = patch.GetRawText(), baseHash = expected.Hash }
            : new { raw = patch.GetRawText(), baseHash = expected.Hash, replacePaths = replacements };
        // Once dispatched, drain the bounded request even when setup is cancelled.
        // A cancelled local wait cannot prove that a remote write was rolled back.
        bool publishes = PublishesProvider(patch);
        // The cancellation check, dispatch and write time share one gate, so a drain that finds no
        // dispatch knows none can follow.
        var dispatchGate = new object();
        bool dispatched = false;
        long writtenAt = 0;
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool WasDispatched()
        {
            lock (dispatchGate) return dispatched;
        }
        long GetWriteTime()
        {
            lock (dispatchGate) return writtenAt;
        }
        void Written()
        {
            lock (dispatchGate) writtenAt = Time.GetTimestamp();
            written.TrySetResult();
        }
        void Journal()
        {
            lock (dispatchGate)
            {
                ct.ThrowIfCancellationRequested();
                BeforeMutationDispatch?.Invoke();
                dispatched = true;
            }
        }
        // A cancelled publication whose frame still waits behind other sends is withdrawn rather than
        // written after its owner returns; a withdrawal keeps draining its admitted request.
        var request = publishes
            ? _transport.RequestMutationCancellableUntilSentAsync("config.patch", parameters,
                PublicationTimeoutMs, ct, Journal, Written)
            : _transport.RequestMutationAsync("config.patch", parameters, RequestTimeoutMs, ct, Journal);
        var response = publishes
            ? await DrainPublicationAsync(request, WasDispatched, written.Task, GetWriteTime, ct).ConfigureAwait(false)
            : await request.ConfigureAwait(false);
        if (!response.TryGetProperty("hash", out var hash) || hash.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(hash.GetString()) || hash.GetString()!.Length > 512)
            throw new InvalidDataException("The Gateway did not acknowledge the persisted configuration revision.");
        LastConfirmedHash = hash.GetString();
        RequireOwner();
    }

    public async Task<bool> SupportsEffortMetadataAsync(CancellationToken ct)
    {
        RequireOwner();
        // config.patch has no dry-run. Every protocol-4 Gateway that predates
        // the effort keys serves config.schema, so one that does not list it is newer.
        if (!_transport.Methods.Contains("config.schema", StringComparer.Ordinal))
            return true;
        var response = await _transport.RequestAsync("config.schema", new { }, 15_000, ct).ConfigureAwait(false);
        RequireOwner();
        if (response.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The Gateway did not return a configuration schema.");
        // Never log the schema: only whether it names every effort key.
        string schema = response.GetRawText();
        return LocalAiGatewayProviderDefinition.EffortMetadataKeys.All(
            key => schema.Contains(key, StringComparison.Ordinal));
    }

    // Shutdown cancels the wait. A frame still queued behind other sends is withdrawn: it reached no
    // Gateway, so that is a plain cancellation. A written frame keeps waiting for its acknowledgement
    // as long as a withdrawal would, measured from the write like a reply timeout, and a write already
    // in progress gets the same bound to finish. Without an acknowledgement the receipt stays pending,
    // and the next start settles it from Gateway readback.
    private async Task<JsonElement> DrainPublicationAsync(
        Task<JsonElement> request, Func<bool> dispatched, Task written, Func<long> writtenAt, CancellationToken ct)
    {
        try
        {
            return await request.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception refused) when (ct.IsCancellationRequested &&
            refused is OperationCanceledException or GatewayRequestNotSentException)
        {
            try
            {
                if (!request.IsCompleted && !written.IsCompleted && dispatched())
                {
                    try { await Task.WhenAny(request, written).WaitAsync(CancelledPublicationDrain, Time).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
                if (request.IsCompleted)
                    return await request.ConfigureAwait(false);
                if (written.IsCompleted)
                {
                    TimeSpan left = CancelledPublicationDrain - Time.GetElapsedTime(writtenAt());
                    if (left > TimeSpan.Zero)
                    {
                        try { return await request.WaitAsync(left, Time).ConfigureAwait(false); }
                        catch (TimeoutException) { }
                    }
                }
            }
            catch (GatewayRequestNotSentException) { }
            _ = request.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            // A send that refused the frame before the wait began is the same cancellation.
            if (refused is GatewayRequestNotSentException)
                throw new OperationCanceledException(refused.Message, refused, ct);
            throw;
        }
    }

    private static bool PublishesProvider(JsonElement patch) =>
        patch.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Object &&
        models.TryGetProperty("providers", out var providers) && providers.ValueKind == JsonValueKind.Object &&
        providers.TryGetProperty("llamacpp", out var provider) && provider.ValueKind == JsonValueKind.Object;

    private void RequireOwner()
    {
        if (!_transport.IsConnected || _transport.Route != _owner || _transport.Generation != _generation)
            throw new InvalidOperationException("The bound Local AI Gateway is offline or its session changed. Reconnect the original Gateway before retrying.");
        if (!_transport.Methods.Contains("config.get", StringComparer.Ordinal) ||
            !_transport.Methods.Contains("config.patch", StringComparer.Ordinal) ||
            !_transport.OperatorScopes.Contains("operator.admin", StringComparer.Ordinal))
            throw new InvalidOperationException("The bound Gateway does not grant guarded Local AI configuration access.");
    }
}
