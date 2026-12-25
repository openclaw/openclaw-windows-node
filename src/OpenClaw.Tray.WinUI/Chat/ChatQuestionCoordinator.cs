using OpenClaw.Shared;
using OpenClawTray.Services;

namespace OpenClawTray.Chat;

// LocallyExpired: the local deadline passed, but the Gateway outcome is still unknown.
internal sealed record ChatQuestionPrompt(
    GatewayQuestionRequest Request, bool Submitting = false, string? Error = null,
    bool NeedsRefresh = false, long Revision = 0, bool AwaitingResolution = false, bool LocallyExpired = false);
internal sealed record ChatQuestionSnapshot(IReadOnlyList<ChatQuestionPrompt> Prompts, bool Connected, string? Error);

/// <summary>
/// Owns transient question recovery and submissions for one gateway bridge.
/// This domain is independent of transcript runs: questions can outlive a turn.
/// No answers or question drafts are persisted.
/// </summary>
internal sealed class ChatQuestionCoordinator : IDisposable
{
    internal const string ReadError = "An agent question could not be read. Open web chat to respond.";
    private const string UnconfirmedError = "The answer was not confirmed. Checking its status.";
    private const int MaxRetryShift = 2;
    // Consecutive failed reads before the checking notice becomes a read error.
    private const int FailuresBeforeNotice = 3;
    private readonly IChatQuestionGateway _gateway;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, ChatQuestionPrompt> _prompts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Status, long Revision)> _resolved = new(StringComparer.Ordinal);
    private ITimer? _expiry;
    private ITimer? _retry;
    private Task? _refreshTask;
    private int _retryAttempt;
    private int _failedRefreshes;
    private long _retryVersion;
    private long _generation;
    private long _revision;
    private bool _started;
    private bool _disposed;
    private bool _connected;
    // Set by a FORBIDDEN question.list. While set, no retry timer exists, none can be armed and no
    // read is admitted; only a connection change clears it.
    private bool _accessDenied;
    private string? _error;

    internal ChatQuestionCoordinator(IChatQuestionGateway gateway, TimeProvider? clock = null)
    {
        _gateway = gateway;
        _clock = clock ?? TimeProvider.System;
    }

    internal event EventHandler? Changed;

    internal ChatQuestionSnapshot Snapshot()
    {
        lock (_gate)
            return new(_prompts.Values.OrderBy(prompt => prompt.Request.CreatedAtMs).ToArray(), _connected, _error);
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
                return;
            _started = true;
            _gateway.QuestionReceived += OnQuestion;
            _gateway.QuestionProtocolError += OnProtocolError;
            _gateway.StatusChanged += OnStatus;
            _connected = _gateway.IsConnected;
            _expiry = _clock.CreateTimer(_ => Expire(), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        }
        if (_gateway.IsConnected)
            _ = RefreshAsync();
    }

    internal Task RefreshAsync() => RefreshAsync(resetRetry: true);

    private Task RefreshAsync(bool resetRetry)
    {
        long generation;
        long revision;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_disposed || !_connected)
                return Task.CompletedTask;
            // No automatic read reaches a denied connection: not a retry timer that fired as the denial landed,
            // nor Start racing the Connected callback for the same connection. A connection change clears it first.
            if (_accessDenied)
                return Task.CompletedTask;
            if (_refreshTask is not null)
                return _refreshTask;
            CancelRetryLocked();
            if (resetRetry)
                _retryAttempt = 0;
            generation = _generation;
            revision = _revision;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _refreshTask = completion.Task;
        }
        _ = RefreshCoreAsync(generation, revision, completion);
        return completion.Task;
    }

    private async Task RefreshCoreAsync(long generation, long revision, TaskCompletionSource completion)
    {
        var complete = false;
        var retryAllowed = true;
        var denied = false;
        var read = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var result = await _gateway.ListQuestionsAsync().ConfigureAwait(false);
            string[] missing;
            lock (_gate)
            {
                if (!Current(generation))
                    return;
                _error = null;
                if (!result.IsSupported)
                {
                    foreach (var (id, prompt) in _prompts.ToArray())
                    {
                        if (!prompt.NeedsRefresh || prompt.Submitting)
                            continue;
                        // Polling stops. A local expiry becomes bounded history whose outcome stays unconfirmed.
                        _prompts[id] = prompt with
                        {
                            Error = ReadError, NeedsRefresh = !prompt.LocallyExpired || prompt.AwaitingResolution,
                        };
                    }
                    Trim();
                    retryAllowed = false;
                    complete = true;
                    return;
                }
                // Fence each identity independently so a live event cannot hide unrelated recovered prompts.
                foreach (var request in result.Questions)
                    if (!_prompts.TryGetValue(request.Id, out var prior) || prior.Revision <= revision)
                        Store(request, recovered: true);
                read.UnionWith(result.Questions.Select(request => request.Id));
                missing = _prompts.Values
                    .Where(prompt => (prompt.Request.Status == "pending" || prompt.NeedsRefresh || prompt.LocallyExpired)
                        && prompt.Revision <= revision
                        && !read.Contains(prompt.Request.Id))
                    .Select(prompt => prompt.Request.Id).ToArray();
            }
            Notify();
            var recovered = await Task.WhenAll(missing.Select(id =>
                RecoverQuestionAsync(id, generation, revision))).ConfigureAwait(false);
            read.UnionWith(missing.Where((_, index) => recovered[index]));
            complete = recovered.All(success => success);
        }
        catch (Exception ex) when (GatewayRequestErrors.Code(ex) == "FORBIDDEN")
        {
            // The Gateway refuses this connection; an unchanged denial would refuse every retry. Reconnect re-reads.
            Logger.Warn("[ChatQuestions] Question access denied; recovery paused until reconnect.");
            retryAllowed = false;
            denied = true;
        }
        catch (Exception ex)
        {
            // Recovery retries automatically while connected, so a failed read is not a user action.
            Logger.Warn($"[ChatQuestions] Recovery failed: {ex.GetType().Name}");
        }
        finally
        {
            lock (_gate)
            {
                if (Current(generation) && ReferenceEquals(_refreshTask, completion.Task))
                {
                    _accessDenied = denied;
                    // A retry armed while this read was in flight would only be refused again.
                    if (denied)
                        CancelRetryLocked();
                    if (complete)
                        _failedRefreshes = 0;
                    // No retry follows a denial, so unread prompts get the notice now.
                    else if (denied || ++_failedRefreshes >= FailuresBeforeNotice)
                        MarkUnreadLocked(includeUncertain: denied, read);
                    var needsRecovery = _prompts.Values.Any(prompt => prompt.NeedsRefresh && !prompt.Submitting);
                    _refreshTask = null;
                    if (complete && !needsRecovery)
                        _retryAttempt = 0;
                    else if (retryAllowed)
                        ScheduleRetryLocked(generation);
                }
            }
            completion.TrySetResult();
            Notify();
        }
    }

    private async Task<bool> RecoverQuestionAsync(string id, long generation, long revision)
    {
        try
        {
            var request = await _gateway.GetQuestionAsync(id).ConfigureAwait(false);
            lock (_gate)
            {
                if (!Current(generation))
                    return true;
                if (request.Id != id)
                    throw new InvalidOperationException("Question identity changed during recovery.");
                if (_prompts.TryGetValue(id, out var prior) && prior.Revision <= revision)
                    Store(request, recovered: true);
            }
            return true;
        }
        catch (GatewayQuestionUnavailableException)
        {
            lock (_gate)
                if (Current(generation) && _prompts.TryGetValue(id, out var prior) && prior.Revision <= revision)
                    Resolve(id, "unavailable");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[ChatQuestions] Question recovery failed: {ex.GetType().Name}");
            lock (_gate)
            {
                if (!Current(generation))
                    return true;
                if (_prompts.TryGetValue(id, out var prior) && prior.Revision <= revision)
                    _prompts[id] = prior with { NeedsRefresh = true };
            }
            return false;
        }
        finally
        {
            Notify();
        }
    }

    // Matches the web Control UI: retry after 1, 2 and 4 seconds, then every 4 seconds while connected.
    private void ScheduleRetryLocked(long generation)
    {
        if (!Current(generation) || _retry is not null)
            return;
        // Nothing re-reads a denied connection automatically, so no prompt may promise a status check.
        if (_accessDenied)
        {
            MarkUnreadLocked(includeUncertain: true);
            return;
        }
        var delay = TimeSpan.FromSeconds(1 << _retryAttempt);
        _retryAttempt = Math.Min(_retryAttempt + 1, MaxRetryShift);
        var version = ++_retryVersion;
        _retry = _clock.CreateTimer(_ =>
        {
            lock (_gate)
            {
                if (!Current(generation) || _retryVersion != version)
                    return;
                CancelRetryLocked();
            }
            _ = RefreshAsync(resetRetry: false);
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    // An in-flight refresh re-arms from its own completion check.
    private void ArmRecoveryLocked()
    {
        if (_retry is not null || _refreshTask is not null
            || !_prompts.Values.Any(prompt => prompt.NeedsRefresh && !prompt.Submitting))
            return;
        _retryAttempt = 0;
        ScheduleRetryLocked(_generation);
    }

    // Uncertain answers keep their checking notice while retries can still settle them.
    private void MarkUnreadLocked(bool includeUncertain, IReadOnlySet<string>? read = null)
    {
        foreach (var (id, prompt) in _prompts.ToArray())
            // A question this refresh read is not unread. Local expiry is not a read.
            if (prompt is { NeedsRefresh: true, Submitting: false }
                && (includeUncertain || !prompt.AwaitingResolution) && read?.Contains(id) != true)
                _prompts[id] = prompt with { Error = ReadError };
    }

    private void CancelRetryLocked()
    {
        _retryVersion++;
        _retry?.Dispose();
        _retry = null;
    }

    internal async Task SubmitAsync(string sessionKey, string? agentId, string id,
        IReadOnlyDictionary<string, string[]>? answers)
    {
        long generation;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (!_prompts.TryGetValue(id, out var prompt)
                || !Matches(prompt.Request, sessionKey, agentId))
                throw new InvalidOperationException("Question does not belong to this conversation.");
            if (prompt.Submitting || prompt.NeedsRefresh || prompt.Request.Status != "pending")
                return;
            if (!_connected || prompt.Request.ExpiresAtMs <= _clock.GetUtcNow().ToUnixTimeMilliseconds())
            {
                _prompts[id] = prompt with { Error = "This question is expired or disconnected." };
                generation = -1;
            }
            else
            {
                if (answers is not null)
                {
                    answers = answers.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
                    ChatQuestionDraft.Validate(prompt.Request, answers);
                }
                generation = _generation;
                _prompts[id] = prompt with { Submitting = true, Error = null, Revision = ++_revision };
            }
        }
        Notify();
        if (generation < 0)
            return;
        try
        {
            var status = await _gateway.ResolveQuestionAsync(id, answers).ConfigureAwait(false);
            if (status != (answers is null ? "cancelled" : "answered"))
                throw new InvalidOperationException("Unexpected question resolution.");
            lock (_gate)
            {
                if (!Current(generation))
                    return;
                if (!_resolved.ContainsKey(id))
                    Resolve(id, status);
            }
        }
        catch (GatewayQuestionUnavailableException)
        {
            lock (_gate)
                if (Current(generation) && !_resolved.ContainsKey(id))
                    Resolve(id, "unavailable");
        }
        catch (GatewayQuestionAlreadyTerminalException)
        {
            long revision;
            lock (_gate)
            {
                if (!Current(generation) || _resolved.ContainsKey(id) || !_prompts.TryGetValue(id, out var prompt))
                    return;
                revision = ++_revision;
                _prompts[id] = prompt with
                {
                    Submitting = false, NeedsRefresh = true, AwaitingResolution = true, Revision = revision,
                    Error = "This question is being resolved. Checking its status.",
                };
            }
            Notify();
            await RecoverQuestionAsync(id, generation, revision).ConfigureAwait(false);
            lock (_gate)
                if (Current(generation) && _prompts.TryGetValue(id, out var prompt) && prompt.NeedsRefresh)
                {
                    _retryAttempt = 0;
                    ScheduleRetryLocked(generation);
                }
        }
        // Nothing was written in either case, so a local expiry no longer has an uncertain answer.
        catch (GatewayQuestionInvalidAnswerException)
        {
            lock (_gate)
                if (Current(generation) && !_resolved.ContainsKey(id) && _prompts.TryGetValue(id, out var prompt))
                    _prompts[id] = prompt.Request.Status != "pending" ? prompt with { AwaitingResolution = false }
                        : prompt with
                        {
                            Submitting = false, NeedsRefresh = false, AwaitingResolution = false, Revision = ++_revision,
                            Error = "Choose a valid answer for each question.",
                        };
        }
        catch (GatewayRequestNotSentException)
        {
            lock (_gate)
                if (Current(generation) && _prompts.TryGetValue(id, out var prompt))
                    _prompts[id] = prompt.Request.Status != "pending" ? prompt with { AwaitingResolution = false }
                        : prompt with
                        {
                            Submitting = false, AwaitingResolution = false, Revision = ++_revision,
                            Error = "Could not submit your answer. Try again.",
                        };
        }
        catch (Exception ex)
        {
            Logger.Warn($"[ChatQuestions] Submission failed: {ex.GetType().Name}");
            lock (_gate)
            {
                if (!Current(generation))
                    return;
                // A local expiry during the request leaves the answer just as unconfirmed.
                if (_prompts.TryGetValue(id, out var prompt)
                    && (prompt.Request.Status == "pending" || prompt.AwaitingResolution))
                    _prompts[id] = prompt with
                    {
                        Submitting = false,
                        NeedsRefresh = true,
                        AwaitingResolution = true,
                        Revision = ++_revision,
                        Error = UnconfirmedError,
                    };
                _retryAttempt = 0;
                ScheduleRetryLocked(generation);
            }
        }
        Notify();
    }

    internal static bool Matches(GatewayQuestionRequest request, string sessionKey, string? agentId) =>
        (request.SessionKey is null || string.Equals(request.SessionKey, sessionKey, StringComparison.Ordinal))
        && (request.AgentId is null || string.Equals(request.AgentId, agentId, StringComparison.Ordinal));

    private bool Current(long generation) => !_disposed && _connected && _generation == generation;

    private void OnQuestion(object? sender, GatewayQuestionEvent evt)
    {
        lock (_gate)
        {
            if (_disposed || !_connected)
                return;
            if (evt.Request is { } request)
                Store(request);
            else
                Resolve(evt.Id, evt.Status);
            ArmRecoveryLocked();
        }
        Notify();
    }

    private void Store(GatewayQuestionRequest request, bool recovered = false)
    {
        _prompts.TryGetValue(request.Id, out var previous);
        if (_resolved.TryGetValue(request.Id, out var terminal))
            request = request with { Status = terminal.Status };
        else if (request.Status != "pending")
            _resolved[request.Id] = (request.Status, _revision + 1);
        var locallyExpired = request.Status == "pending"
            && request.ExpiresAtMs <= _clock.GetUtcNow().ToUnixTimeMilliseconds();
        // ALREADY_TERMINAL and a local expiry during submission both leave a Gateway commit unknown.
        // A pending read cannot make that answer safe to submit again.
        var awaitingResolution = request.Status == "pending"
            && (previous?.AwaitingResolution == true || (locallyExpired && previous?.Submitting == true));
        if (locallyExpired)
            request = request with { Status = "expired" };
        var pending = request.Status == "pending";
        _prompts[request.Id] = new(request,
            Submitting: pending && previous?.Submitting == true,
            // A successful read retires a read notice; an uncertain answer is still being checked.
            Error: awaitingResolution && recovered && previous?.Error == ReadError ? UnconfirmedError
                : (pending && !recovered) || awaitingResolution ? previous?.Error : null,
            // A pending read past the local deadline waits for the Gateway's own expiry.
            NeedsRefresh: locallyExpired || awaitingResolution
                || (pending && !recovered && previous?.NeedsRefresh == true),
            Revision: ++_revision, AwaitingResolution: awaitingResolution, LocallyExpired: locallyExpired);
        Trim();
    }

    private void Resolve(string id, string status)
    {
        _revision++;
        _resolved[id] = (status, _revision);
        if (_prompts.TryGetValue(id, out var prompt))
            _prompts[id] = prompt with
            {
                Request = prompt.Request with { Status = status }, Submitting = false,
                NeedsRefresh = false, AwaitingResolution = false, LocallyExpired = false,
                Error = null, Revision = _revision,
            };
        Trim();
    }

    private void Trim()
    {
        while (_resolved.Count > 256)
            _resolved.Remove(_resolved.MinBy(pair => pair.Value.Revision).Key);
        foreach (var prompt in _prompts.Values.Where(prompt => prompt.Request.Status != "pending"
                     && !prompt.NeedsRefresh && !prompt.AwaitingResolution)
                     .OrderByDescending(prompt => prompt.Request.CreatedAtMs).Skip(3).ToArray())
            _prompts.Remove(prompt.Request.Id);
    }

    private void OnStatus(object? sender, ConnectionStatus status)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _generation++;
            CancelRetryLocked();
            _refreshTask = null;
            _retryAttempt = 0;
            _failedRefreshes = 0;
            _accessDenied = false;
            _connected = status == ConnectionStatus.Connected;
            foreach (var pair in _prompts.ToArray())
                _prompts[pair.Key] = pair.Value with
                {
                    Submitting = false,
                    NeedsRefresh = pair.Value.Request.Status == "pending" || pair.Value.LocallyExpired,
                    // A reply that could settle an uncertain answer is lost with this connection.
                    Error = pair.Value.AwaitingResolution ? pair.Value.Error ?? UnconfirmedError : pair.Value.Error,
                    Revision = ++_revision,
                };
        }
        Notify();
        if (status == ConnectionStatus.Connected)
            _ = RefreshAsync();
    }

    private void OnProtocolError(object? sender, EventArgs args)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _error = ReadError;
            ScheduleRetryLocked(_generation);
        }
        Notify();
    }

    private void Expire()
    {
        var changed = false;
        lock (_gate)
        {
            if (_disposed)
                return;
            foreach (var pair in _prompts.ToArray())
            {
                if (pair.Value.Request.Status != "pending"
                    || pair.Value.Request.ExpiresAtMs > _clock.GetUtcNow().ToUnixTimeMilliseconds())
                    continue;
                // Local clock expiry is not an authoritative terminal tombstone.
                // Submit-time errors no longer apply; uncertain answers and unread questions keep their notice.
                // An answer still in flight is uncertain until its reply or a Gateway read settles it.
                _prompts[pair.Key] = pair.Value with
                {
                    Request = pair.Value.Request with { Status = "expired" },
                    Submitting = false, NeedsRefresh = true, LocallyExpired = true, Revision = ++_revision,
                    AwaitingResolution = pair.Value.AwaitingResolution || pair.Value.Submitting,
                    Error = pair.Value.AwaitingResolution || pair.Value.Error == ReadError ? pair.Value.Error : null,
                };
                changed = true;
            }
            Trim();
            if (changed)
                ArmRecoveryLocked();
            _expiry?.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        }
        if (changed)
            Notify();
    }

    private void Notify() => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _generation++;
            _expiry?.Dispose();
            CancelRetryLocked();
            _refreshTask = null;
            _gateway.QuestionReceived -= OnQuestion;
            _gateway.QuestionProtocolError -= OnProtocolError;
            _gateway.StatusChanged -= OnStatus;
            _prompts.Clear();
            _resolved.Clear();
        }
    }
}
