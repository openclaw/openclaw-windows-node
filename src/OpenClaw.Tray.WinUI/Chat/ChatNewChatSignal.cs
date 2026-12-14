// Tells the Gateway about a new chat on screen before it exists (sessions.newChat.shown) with the web
// Control UI's rules (openclaw/openclaw ui/src/pages/new-session/new-chat-preload.ts), so a Gateway that
// manages a local model can load it before the first message:
// - a new chat is reported when it is shown (opened, or shown again after it was hidden), when its window is
//   activated (the user returned to it) and when its agent or model changes; otherwise the same target is not
//   reported twice on one connection, and a new connection is told again;
// - nothing is reported for a hidden window (the owner reports null), and nothing is sent to a Gateway
//   whose hello-ok does not advertise the method, or after an "unknown method" reply on that connection;
// - one report per dispatcher turn and no retry: when a report fails, the model loads with the first
//   message, as it did before. Failures are only logged;
// - a report still on its way is withdrawn as soon as its owner shows another new chat or none, before
//   the next dispatcher turn: one queued behind another frame is then not sent. A frame already being
//   written still reaches the Gateway;
// - once the Gateway accepted a report, it is told once (shown: false) when no owner shows a reported new
//   chat any more on that connection, so a model load it queued for the page does not start;
// - a new operator client starts with nothing shown: after a switch to another saved Gateway, what the
//   owners showed belongs to the previous Gateway, which is never reported to the new one. The Workspace
//   window shows its new chat again once the chat page shows the new Gateway's conversation.
// Owners report null for a chat that would run on another machine or one already created; the second is
// declared with sessions.viewers.set (ChatSessionViewers) instead. A chat that leaves its agent to the Gateway
// is reported with the default agent of the connection's hello-ok, and not at all when it names none to use.
//
// Usage:
//   var signal = new ChatNewChatSignal(logger, dispatcherQueue.AsPost());
//   signal.SetClient(operatorClient);
//   signal.Show(workspace, NewChatTarget.Create("main", "llama-cpp/qwen3")); // a new chat is on screen
//   signal.Focus(workspace);                                                  // its window was activated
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
    // Each owner's report on its way. Whoever removes one disposes it, cancelling it first to withdraw it.
    private readonly Dictionary<object, CancellationTokenSource> _pending = new(ReferenceEqualityComparer.Instance);
    // The last report the Gateway accepted on _epoch, until it is told that no new chat is shown.
    private NewChatTarget? _accepted;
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
        CancellationTokenSource[] withdrawn;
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
            // The next synchronization treats the new client's connection as one that was told nothing, and
            // forgets what the owners reported, since they now show nothing.
            _epoch = null;
            withdrawn = TakePendingLocked();
            if (client is not null)
            {
                client.StatusChanged += OnConnectionStatusChanged;
                client.HandshakeSucceeded += OnHandshakeSucceeded;
            }
        }
        Withdraw(withdrawn);
        Schedule();
    }

    /// <summary>
    /// Records the new chat <paramref name="owner"/> shows, or null when it shows none (hidden, minimized,
    /// another page, another chat, created, placed on another machine, closed).
    /// </summary>
    public void Show(object owner, NewChatTarget? target)
    {
        ArgumentNullException.ThrowIfNull(owner);
        CancellationTokenSource? withdrawn;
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
            // A report queued behind another frame can be written before the next dispatcher turn, so it is
            // withdrawn now. It may never have been sent: the owner's next new chat is reported, even the same one.
            if (_pending.Remove(owner, out withdrawn))
                _reported.Remove(owner);
        }
        Withdraw(withdrawn);
        Schedule();
    }

    /// <summary>
    /// Reports the new chat <paramref name="owner"/> shows again: its window was activated, the user returned to
    /// it, and the Gateway loads its model again. Nothing is sent when the owner shows none.
    /// </summary>
    public void Focus(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            // Also after Dispose, which clears what the owners show.
            if (!_shown.ContainsKey(owner)) return;
            // What the owner reported is forgotten, so the next synchronization reports the same target again.
            _reported.Remove(owner);
        }
        Schedule();
    }

    public void Dispose()
    {
        CancellationTokenSource[] withdrawn;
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
            withdrawn = TakePendingLocked();
        }
        Withdraw(withdrawn);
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
        NewChatTarget? hidden = null;
        List<CancellationTokenSource> withdrawn = [];
        List<(object Owner, NewChatTarget Target, CancellationTokenSource Report, CancellationToken Cancellation)> reports = [];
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
                _accepted = null;
                _unsupported = false;
            }
            // An owner that shows nothing is forgotten, so showing it again reports again. This also runs on a
            // connection that reports nothing more, so a window that closed meanwhile is not kept here.
            foreach (var owner in _reported.Keys.Where(owner => !_shown.ContainsKey(owner)).ToArray())
                _reported.Remove(owner);
            if (client is null || current is not { } connected || _unsupported || !NewChatShown.IsAdvertised(client))
                return;
            epoch = connected;
            foreach (var (owner, shown) in _shown)
            {
                // A chat on the Gateway's default agent names the one this connection's hello-ok gave, and is not
                // reported when the Gateway gave none it would use.
                if (shown.WithDefaultAgent(client.DefaultAgentId) is not { } target) continue;
                if (_reported.TryGetValue(owner, out var reported) && reported == target) continue;
                _reported[owner] = target;
                // A report made on the previous connection gives way to this one.
                if (_pending.Remove(owner, out var previous))
                    withdrawn.Add(previous);
                var report = new CancellationTokenSource();
                _pending[owner] = report;
                reports.Add((owner, target, report, report.Token));
            }
            // No owner shows a reported new chat any more: the Gateway must not start a load it queued for one.
            if (_accepted is { } accepted && _reported.Count == 0)
            {
                _accepted = null;
                hidden = accepted;
            }
        }
        Withdraw(withdrawn);
        if (hidden is not null)
            _ = ReportHiddenAsync(client, hidden, epoch);
        foreach (var (owner, target, report, cancellation) in reports)
            _ = ReportAsync(client, owner, target, epoch, report, cancellation);
    }

    // Removes every pending report; the caller withdraws them after leaving the lock.
    private CancellationTokenSource[] TakePendingLocked()
    {
        var pending = _pending.Values.ToArray();
        _pending.Clear();
        return pending;
    }

    // Called outside the lock: cancellation runs the withdrawn report's continuations synchronously.
    private static void Withdraw(CancellationTokenSource? report)
    {
        if (report is null) return;
        report.Cancel();
        report.Dispose();
    }

    private static void Withdraw(IEnumerable<CancellationTokenSource> reports)
    {
        foreach (var report in reports)
            Withdraw(report);
    }

    private async Task ReportAsync(
        IOperatorGatewayClient client, object owner, NewChatTarget target, long epoch,
        CancellationTokenSource report, CancellationToken cancellation)
    {
        try
        {
            await client.ReportNewChatShownAsync(target, epoch, cancellation).ConfigureAwait(false);
            bool hidden = false;
            lock (_gate)
            {
                if (ReferenceEquals(_client, client) && _epoch == epoch)
                {
                    _accepted = target;
                    // Its owner stopped showing it while the reply was on its way.
                    hidden = !_shown.ContainsKey(owner);
                }
            }
            if (hidden) Schedule();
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
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            // Withdrawn: its owner shows another new chat or none, the client changed, or the signal was disposed.
        }
        catch (Exception ex)
        {
            // Agent ids and model names stay out of the log; the model simply loads with the first message.
            _logger.Debug($"[NewChatSignal] {NewChatShown.Method} failed ({ex.GetType().Name}); not retried.");
        }
        finally
        {
            bool settled;
            lock (_gate)
            {
                // Still the owner's report: it ends here, so a later change does not take it for one on its way.
                settled = _pending.TryGetValue(owner, out var current) && ReferenceEquals(current, report) &&
                          _pending.Remove(owner);
            }
            if (settled) report.Dispose();
        }
    }

    private async Task ReportHiddenAsync(IOperatorGatewayClient client, NewChatTarget accepted, long epoch)
    {
        try
        {
            await client.ReportNewChatHiddenAsync(accepted, epoch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug($"[NewChatSignal] {NewChatShown.Method} (shown: false) failed ({ex.GetType().Name}); not retried.");
        }
    }
}
