// Tells the Gateway about a new chat on screen before it exists (sessions.newChat.shown) with the web
// Control UI's rules (openclaw/openclaw ui/src/pages/new-session/new-chat-preload.ts), so a Gateway that
// manages a local model can load it before the first message:
// - a new chat is reported when it is shown (opened, or shown again after it was hidden) and again when
//   its agent or model changes; the same target is not reported twice on one connection, and a new
//   connection is told again;
// - nothing is sent for a hidden window (the owner reports null), unless hello-ok advertises the method,
//   or after an "unknown method" reply on that connection;
// - one report per dispatcher turn and no retry: when a report fails, the model loads with the first
//   message, as it did before. Failures are only logged;
// - a new operator client starts with nothing shown: after a switch to another saved Gateway, what the
//   owners showed belongs to the previous Gateway, which is never reported to the new one. The Workspace
//   window shows its new chat again once the chat page shows the new Gateway's conversation.
// Owners report null for a chat that would run on another machine or one already created; the second is
// declared with sessions.viewers.set (ChatSessionViewers) instead.
//
// Usage:
//   var signal = new ChatNewChatSignal(logger, dispatcherQueue.AsPost());
//   signal.SetClient(operatorClient);
//   signal.Show(workspace, NewChatTarget.Create("main", "llama-cpp/qwen3")); // a new chat is on screen
//   signal.Show(workspace, null);                                             // hidden, left or created

using OpenClaw.Shared;

namespace OpenClawTray.Chat;

/// <summary>A new-chat draft a composer shows: its local key and the chat it would start.</summary>
internal sealed record ShownNewChat(string DraftKey, NewChatTarget Target);

/// <summary>
/// Owns this app's new-chat reports for the current operator connection. Members are safe to call from
/// any thread; reports start on the dispatcher supplied as <c>post</c>.
/// </summary>
public sealed class ChatNewChatSignal : IDisposable
{
    private readonly object _gate = new();
    private readonly IOpenClawLogger _logger;
    private readonly Action<Action>? _post;
    private readonly Dictionary<object, NewChatTarget> _shown = new(ReferenceEqualityComparer.Instance);
    // What each owner reported on _epoch; forgotten when the owner shows nothing, so showing it again reports again.
    private readonly Dictionary<object, NewChatTarget> _reported = new(ReferenceEqualityComparer.Instance);
    private readonly CancellationTokenSource _lifetime = new();
    private IOperatorGatewayClient? _client;
    private long? _epoch;
    private bool _unsupported;
    private bool _scheduled;
    private bool _disposed;

    public ChatNewChatSignal(IOpenClawLogger logger, Action<Action>? post)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _post = post;
    }

    /// <summary>
    /// Follows a new operator client. Its connections start with nothing reported and nothing shown: what
    /// the owners showed was for the previous client's Gateway, and they show again for the new one.
    /// </summary>
    public void SetClient(IOperatorGatewayClient? client)
    {
        lock (_gate)
        {
            if (_disposed || ReferenceEquals(client, _client)) return;
            if (_client is { } previous)
            {
                previous.StatusChanged -= OnConnectionStatusChanged;
                previous.HandshakeSucceeded -= OnHandshakeSucceeded;
            }
            _client = client;
            // The new client may belong to another saved Gateway, which must not learn what was shown for this one.
            _shown.Clear();
            // The next synchronization treats the new client's connection as one that was told nothing; until
            // then no owner (a window that may close meanwhile) stays referenced here.
            _reported.Clear();
            _epoch = null;
            if (client is not null)
            {
                client.StatusChanged += OnConnectionStatusChanged;
                client.HandshakeSucceeded += OnHandshakeSucceeded;
            }
        }
        Schedule();
    }

    /// <summary>
    /// Records the new chat <paramref name="owner"/> shows, or null when it shows none (hidden, minimized,
    /// another page, another chat, created, placed on another machine, closed).
    /// </summary>
    public void Show(object owner, NewChatTarget? target)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            if (_disposed) return;
            if (target is null)
            {
                if (!_shown.Remove(owner)) return;
            }
            else
            {
                if (_shown.TryGetValue(owner, out var current) && current == target) return;
                _shown[owner] = target;
            }
        }
        Schedule();
    }

    public void Dispose()
    {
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
            _reported.Clear();
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void OnConnectionStatusChanged(object? sender, ConnectionStatus status) => Schedule();

    private void OnHandshakeSucceeded(object? sender, EventArgs e) => Schedule();

    // One synchronization per dispatcher turn, like the web page's queueMicrotask coalescing.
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
        long epoch;
        CancellationToken lifetime;
        List<NewChatTarget> reports = [];
        lock (_gate)
        {
            _scheduled = false;
            if (_disposed) return;
            client = _client;
            // The epoch is the ready connection's generation: null between connections, new for each one.
            var current = client is { IsConnectedToGateway: true } ? client.SessionMutationConnectionEpoch : null;
            if (current != _epoch)
            {
                // A new connection has been told nothing.
                _epoch = current;
                _reported.Clear();
                _unsupported = false;
            }
            // An owner that shows nothing is forgotten, so showing it again reports again. This also runs on a
            // connection that reports nothing more, so a window that closed meanwhile is not kept here.
            foreach (var owner in _reported.Keys.Where(owner => !_shown.ContainsKey(owner)).ToArray())
                _reported.Remove(owner);
            if (client is null || current is not { } connected || _unsupported || !NewChatShown.IsAdvertised(client))
                return;
            epoch = connected;
            lifetime = _lifetime.Token;
            foreach (var (owner, target) in _shown)
            {
                if (_reported.TryGetValue(owner, out var reported) && reported == target) continue;
                _reported[owner] = target;
                reports.Add(target);
            }
        }
        foreach (var target in reports)
            _ = ReportAsync(client, target, epoch, lifetime);
    }

    private async Task ReportAsync(IOperatorGatewayClient client, NewChatTarget target, long epoch, CancellationToken lifetime)
    {
        try
        {
            await client.ReportNewChatShownAsync(target, epoch, lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (NotSupportedException)
        {
            bool first;
            lock (_gate)
            {
                // Each client numbers its connections from the start, so a replaced client's late reply can carry
                // the current epoch: it stops nothing on the new client. After Dispose there is no client.
                first = ReferenceEquals(_client, client) && _epoch == epoch && !_unsupported;
                if (first) _unsupported = true;
            }
            if (first)
                _logger.Info($"[NewChatSignal] {NewChatShown.Method}: not supported on this connection; not reporting again until it reconnects.");
        }
        catch (Exception ex)
        {
            // Agent ids and model names stay out of the log; the model simply loads with the first message.
            _logger.Debug($"[NewChatSignal] {NewChatShown.Method} failed ({ex.GetType().Name}); not retried.");
        }
    }
}
