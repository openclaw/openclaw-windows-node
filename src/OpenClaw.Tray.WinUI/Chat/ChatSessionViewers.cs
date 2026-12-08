// Tells the Gateway which chats this app shows (sessions.viewers.set) with the web Control UI's
// timing (openclaw/openclaw ui/src/lib/session-viewer-presence.ts, gateway-set-sync-lifecycle.ts and
// gateway-retry.ts), so the Gateway can show presence and load a chat's model when it is opened:
// - each surface reports the chat it shows; the union is declared at most once per dispatcher turn;
// - an unchanged set is not resent on the same connection, and every new connection is told again;
// - one declaration is in flight at a time; a newer one retires the older;
// - a failed declaration is retried after 30 s, doubling to at most 5 minutes; only a different set or a
//   new connection sends sooner, and a different set, a new connection or a success restarts that backoff
//   (a chat reported with other details that declare the same set changes nothing);
// - nothing is sent unless hello-ok advertises the method, so older Gateways never receive it, and an
//   "unknown method" reply stops declarations on that connection. Failures are only logged;
// - a new operator client starts with nothing shown: after a switch to another saved Gateway, the chats
//   shown belong to the previous Gateway, which are never declared to the new one. The Workspace window
//   shows its chat again once the chat page shows the new Gateway's conversation.
// Like the web UI, focus alone sends nothing: a window that is visible but not focused still shows its
// chat (the set also tells the Gateway not to notify about that chat), and the Gateway ignores a set
// that did not change, so only showing a chat again after hiding it loads its model again.
//
// Usage:
//   var viewers = new ChatSessionViewers(logger, dispatcherQueue.AsPost());
//   viewers.SetClient(operatorClient);
//   viewers.Show(workspace, new ViewedChat("agent:main:main", "main")); // the chat is on screen
//   viewers.Show(workspace, null);                                       // minimized, Settings or closed

using OpenClaw.Shared;

namespace OpenClawTray.Chat;

/// <summary>
/// Owns this app's viewer declaration for the current operator connection. Members are safe to call
/// from any thread; declarations start on the dispatcher supplied as <c>post</c>.
/// </summary>
public sealed class ChatSessionViewers : IDisposable
{
    public const string RetryDelayEnvironmentVariable = "OPENCLAW_SESSION_VIEWERS_RETRY_MS";
    // gateway-retry.ts: GATEWAY_RETRY_INITIAL_DELAY_MS and GATEWAY_RETRY_MAX_DELAY_MS.
    private const int DefaultRetryDelayMs = 30_000;
    private const int MinimumRetryDelayMs = 1_000;
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);

    private sealed record Attempt(long Epoch, SessionViewerDeclaration Declaration, CancellationTokenSource Cancellation)
    {
        // Read under the lock at creation; once retired, the source is cancelled and disposed by the retirer.
        public CancellationToken Token { get; } = Cancellation.Token;
    }

    private readonly object _gate = new();
    private readonly IOpenClawLogger _logger;
    private readonly Action<Action>? _post;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _initialRetryDelay;
    private readonly Dictionary<object, ViewedChat> _shown = new(ReferenceEqualityComparer.Instance);
    private IOperatorGatewayClient? _client;
    private long? _epoch;
    // What the Gateway holds for _epoch as far as this app knows; null after a failure (unknown).
    private SessionViewerDeclaration? _declared = SessionViewerDeclaration.None;
    private bool _unsupported;
    private Attempt? _attempt;
    // The set whose failure started the backoff; another set restarts it.
    private SessionViewerDeclaration? _retryDeclaration;
    private ITimer? _retryTimer;
    private object? _retryToken;
    private TimeSpan _nextRetryDelay;
    private bool _scheduled;
    private bool _disposed;

    /// <summary>
    /// The first retry waits <paramref name="initialRetryDelay"/>; when null, <see cref="RetryDelayEnvironmentVariable"/>
    /// sets it (30 s by default).
    /// </summary>
    public ChatSessionViewers(IOpenClawLogger logger, Action<Action>? post, TimeProvider? timeProvider = null,
        TimeSpan? initialRetryDelay = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _post = post;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _initialRetryDelay = initialRetryDelay
            ?? ParseRetryDelay(Environment.GetEnvironmentVariable(RetryDelayEnvironmentVariable));
        _nextRetryDelay = _initialRetryDelay;
    }

    /// <summary>The first retry delay in milliseconds, kept between 1 s and 5 minutes; 30 s when unset or not a number.</summary>
    internal static TimeSpan ParseRetryDelay(string? milliseconds) => TimeSpan.FromMilliseconds(
        int.TryParse(milliseconds, out var value)
            ? Math.Clamp(value, MinimumRetryDelayMs, (int)MaximumRetryDelay.TotalMilliseconds)
            : DefaultRetryDelayMs);

    /// <summary>
    /// Follows a new operator client. Its connections start without a declaration and with nothing shown:
    /// the chats the owners showed were the previous client's Gateway's, and they show again for the new one.
    /// </summary>
    public void SetClient(IOperatorGatewayClient? client)
    {
        CancellationTokenSource? retired;
        lock (_gate)
        {
            if (_disposed || ReferenceEquals(client, _client)) return;
            if (_client is { } previous)
            {
                previous.StatusChanged -= OnConnectionStatusChanged;
                previous.HandshakeSucceeded -= OnHandshakeSucceeded;
            }
            _client = client;
            // The new client may belong to another saved Gateway, which must not learn the chats shown for this one.
            _shown.Clear();
            _epoch = null;
            retired = ForgetConnectionLocked();
            if (client is not null)
            {
                client.StatusChanged += OnConnectionStatusChanged;
                client.HandshakeSucceeded += OnHandshakeSucceeded;
            }
        }
        Retire(retired);
        Schedule();
    }

    /// <summary>
    /// Records the chat <paramref name="owner"/> shows the user, or null when it shows none (hidden,
    /// minimized, another page, closed). Only a change is declared.
    /// </summary>
    public void Show(object owner, ViewedChat? chat)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            if (_disposed) return;
            if (chat is null)
            {
                if (!_shown.Remove(owner)) return;
            }
            else
            {
                if (_shown.TryGetValue(owner, out var current) && current == chat) return;
                _shown[owner] = chat;
            }
        }
        Schedule();
    }

    public void Dispose()
    {
        CancellationTokenSource? retired;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_client is { } client)
            {
                client.StatusChanged -= OnConnectionStatusChanged;
                client.HandshakeSucceeded -= OnHandshakeSucceeded;
            }
            _client = null;
            _shown.Clear();
            CancelRetryTimerLocked();
            retired = RetireAttemptLocked();
        }
        Retire(retired);
    }

    private void OnConnectionStatusChanged(object? sender, ConnectionStatus status) => Schedule();

    private void OnHandshakeSucceeded(object? sender, EventArgs e) => Schedule();

    // One synchronization per dispatcher turn, like the web UI's queueMicrotask coalescing.
    private void Schedule()
    {
        lock (_gate)
        {
            if (_disposed || _scheduled) return;
            _scheduled = true;
        }
        if (_post is { } post)
            post(Sync);
        else
            Sync();
    }

    private void Sync()
    {
        IOperatorGatewayClient? client;
        Attempt? attempt = null;
        CancellationTokenSource? retired = null;
        lock (_gate)
        {
            _scheduled = false;
            if (_disposed) return;
            client = _client;
            var epoch = client is { IsConnectedToGateway: true } ? client.SessionMutationConnectionEpoch : null;
            if (epoch != _epoch)
            {
                // A replaced or lost connection holds no declaration of ours.
                _epoch = epoch;
                retired = ForgetConnectionLocked();
            }
            if (client is null || epoch is not { } current || _unsupported || !SessionViewerPresence.IsAdvertised(client))
            {
                CancelRetryTimerLocked();
            }
            else
            {
                var desired = SessionViewerDeclaration.Create(_shown.Values, client.MainSessionKey);
                // A failed declaration waits for its retry. Only a different set, a new connection or the
                // timer clears the timer, so another event on this connection (the client raises Connected
                // right after HandshakeSucceeded) or a chat reported with other details does not send it
                // again sooner. The set is compared as sent, also when it changed while the failed one was
                // in flight.
                if (_retryDeclaration is not null && !desired.Equals(_retryDeclaration))
                    ResetRetryLocked();
                if (!desired.Equals(_declared) && _retryTimer is null)
                {
                    retired ??= RetireAttemptLocked();
                    CancelRetryTimerLocked();
                    attempt = new Attempt(current, desired, new CancellationTokenSource());
                    _attempt = attempt;
                    _declared = desired;
                }
            }
        }
        Retire(retired);
        if (attempt is not null)
            _ = SendAsync(client!, attempt);
    }

    private async Task SendAsync(IOperatorGatewayClient client, Attempt attempt)
    {
        Exception? failure = null;
        try
        {
            await client.DeclareSessionViewersAsync(attempt.Declaration, attempt.Epoch, attempt.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        TimeSpan? retryDelay = null;
        var current = false;
        lock (_gate)
        {
            // "Unknown method" describes the connection, not the request: a reply to a request that a newer
            // declaration retired still stops declarations on that connection. One from an earlier
            // connection or client does not.
            if (failure is NotSupportedException && ReferenceEquals(client, _client) && attempt.Epoch == _epoch)
                _unsupported = true;
            if (ReferenceEquals(_attempt, attempt))
            {
                current = true;
                _attempt = null;
                if (failure is null)
                {
                    ResetRetryLocked();
                }
                else
                {
                    // The Gateway may or may not hold this set; the next synchronization sends it again.
                    _declared = null;
                    if (failure is not NotSupportedException)
                    {
                        _retryDeclaration = attempt.Declaration;
                        retryDelay = ScheduleRetryLocked();
                    }
                }
            }
        }
        if (!current)
            return; // Retired: whoever retired the attempt cancels and disposes its token source.
        attempt.Cancellation.Dispose();
        if (failure is not null)
            LogFailure(failure, attempt.Declaration, retryDelay);
    }

    private void OnRetryDue(object token)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(token, _retryToken)) return;
            CancelRetryTimerLocked();
        }
        Schedule();
    }

    private TimeSpan ScheduleRetryLocked()
    {
        CancelRetryTimerLocked();
        var delay = _nextRetryDelay;
        _nextRetryDelay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaximumRetryDelay.Ticks));
        var token = new object();
        _retryToken = token;
        _retryTimer = _timeProvider.CreateTimer(_ => OnRetryDue(token), null, delay, Timeout.InfiniteTimeSpan);
        return delay;
    }

    private void ResetRetryLocked()
    {
        CancelRetryTimerLocked();
        _retryDeclaration = null;
        _nextRetryDelay = _initialRetryDelay;
    }

    private void CancelRetryTimerLocked()
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
        _retryToken = null;
    }

    private CancellationTokenSource? ForgetConnectionLocked()
    {
        _declared = SessionViewerDeclaration.None;
        _unsupported = false;
        ResetRetryLocked();
        return RetireAttemptLocked();
    }

    // The caller passes the result to Retire after leaving the lock: cancellation runs continuations
    // synchronously, and a retired attempt's completion never disposes the source itself.
    private CancellationTokenSource? RetireAttemptLocked()
    {
        var retired = _attempt?.Cancellation;
        _attempt = null;
        return retired;
    }

    private static void Retire(CancellationTokenSource? retired)
    {
        if (retired is null) return;
        retired.Cancel();
        retired.Dispose();
    }

    private void LogFailure(Exception failure, SessionViewerDeclaration declaration, TimeSpan? retryDelay)
    {
        // Session keys can carry peer identifiers; log the count and outcome only.
        var detail = $"{SessionViewerPresence.Method} ({declaration.SessionKeys.Count} chats)";
        if (failure is NotSupportedException)
            _logger.Info($"[ChatViewers] {detail}: not supported on this connection; not declaring again until it reconnects.");
        else
            _logger.Debug($"[ChatViewers] {detail} failed ({failure.GetType().Name}); retrying in {retryDelay?.TotalSeconds:0} s.");
    }
}
