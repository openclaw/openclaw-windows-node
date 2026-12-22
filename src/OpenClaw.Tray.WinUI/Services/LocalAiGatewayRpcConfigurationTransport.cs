using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OpenClaw.Connection.LocalAi;
using OpenClaw.SetupEngine;
using OpenClaw.Shared;

namespace OpenClawTray.Services;

internal sealed record LocalAiGatewayConfigurationSnapshot(JsonElement Config, string Hash, object? Owner = null);

/// <summary>
/// The Gateway refused a guarded write because another writer changed its configuration first.
/// Nothing was written. <see cref="OwnedRouteUnchanged"/> says the newer revision left the
/// Local AI route exactly as the write's base saw it, so the operation may run again on it.
/// </summary>
internal sealed class LocalAiGatewayWriteRejectedException : Exception
{
    public LocalAiGatewayWriteRejectedException(bool ownedRouteUnchanged = false)
        : base("The Gateway configuration changed before this Local AI write, so nothing was written.") =>
        OwnedRouteUnchanged = ownedRouteUnchanged;

    public bool OwnedRouteUnchanged { get; }
}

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
    // (same bound as GatewayFileAccessPolicySync's config writes). Other withdrawals keep the
    // shorter bound so shutdown teardown stays bounded.
    private const int PublicationTimeoutMs = 60_000;
    private const int RequestTimeoutMs = 15_000;
    private readonly IGatewayAiSetupTransport _transport;
    private readonly GatewayAiSetupRoute _owner;
    private readonly long _generation;
    public string? LastConfirmedHash { get; private set; }
    public Action? BeforeMutationDispatch { get; set; }
    /// <summary>
    /// Set by the owner for an endpoint-cycle withdrawal: a start waits on it, not shutdown,
    /// so it gets the publication bound. It does not get the publication-only cancellation drain.
    /// </summary>
    internal bool EndpointCycle { get; init; }
    internal TimeSpan CancelledPublicationDrain { get; set; } = TimeSpan.FromMilliseconds(RequestTimeoutMs);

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
        var journalGate = new object();
        long dispatchedAt = 0;
        long GetDispatchTime()
        {
            lock (journalGate) return dispatchedAt;
        }
        JsonElement response;
        try
        {
            var request = _transport.RequestMutationAsync("config.patch",
                parameters,
                publishes || EndpointCycle ? PublicationTimeoutMs : RequestTimeoutMs, ct, () =>
                {
                    lock (journalGate)
                    {
                        ct.ThrowIfCancellationRequested();
                        BeforeMutationDispatch?.Invoke();
                        dispatchedAt = Stopwatch.GetTimestamp();
                    }
                });
            response = publishes
                ? await DrainPublicationAsync(request, GetDispatchTime, ct).ConfigureAwait(false)
                : await request.ConfigureAwait(false);
        }
        catch (Exception ex) when (ConfigPatchResult.IsConfigChangedSinceLoadError(GatewayRequestErrors.Code(ex), ex.Message))
        {
            // The Gateway refuses a write whose base revision moved before writing anything.
            throw new LocalAiGatewayWriteRejectedException();
        }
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

    // Shutdown cancels the wait: it then drains only as long as a withdrawal would, from dispatch.
    // The receipt stays pending, and the next start settles it from Gateway readback.
    private async Task<JsonElement> DrainPublicationAsync(
        Task<JsonElement> request, Func<long> dispatchedAt, CancellationToken ct)
    {
        try
        {
            return await request.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (request.IsCompleted)
                return await request.ConfigureAwait(false);
            TimeSpan left = dispatchedAt() == 0
                ? TimeSpan.Zero
                : CancelledPublicationDrain - Stopwatch.GetElapsedTime(dispatchedAt());
            if (left > TimeSpan.Zero)
            {
                try { return await request.WaitAsync(left).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
            _ = request.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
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
