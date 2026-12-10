// State owner for the "Ask OpenClaw" Home tab: one conversation with the Gateway's built-in setup and
// repair helper (openclaw.chat) for the active Gateway. It owns the transcript, the single in-flight
// turn, the live wizard step or question, readiness and notices. It is WinUI-free; the Reactor view
// renders Snapshot() and calls the action methods. Changed may be raised on a thread-pool thread.
//
// Contract (see docs/ARCHITECTURE.md and the network-handoff skill):
// - A turn is sent exactly once on the captured connection epoch. The producer has no idempotency key
//   or abort, so a user turn is never replayed. A lost reply keeps the row, shows ReplyUnknown and
//   rejoins (input-free welcome, then history) before input is enabled again.
// - History is the machine-wide logbook, not a receipt for a particular request.
// - A Gateway switch (scope change) resets the conversation with a new session id; late results from
//   an older generation are dropped.
// - Sensitive text is never stored in the draft, the transcript or logs.
//
// Usage:
//   var conversation = new AskOpenClawConversation(() => app.GatewayClient, () => PinnedPages.ScopeKey(gatewayId));
//   conversation.Changed += (_, _) => dispatcher.TryEnqueue(Render);
//   await conversation.ActivateAsync();             // when the tab is first shown
//   await conversation.OnConnectionChangedAsync(helperIsVisible: isShown);
//   await conversation.SendMessageAsync("Why is WhatsApp offline?");
//   if (conversation.TakePendingAction() is { } action) { /* open agent, exit, open model settings */ }

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenClaw.Shared;

namespace OpenClawTray.Chat;

public enum AskOpenClawEntryKind
{
    User,
    Assistant,
    SensitiveReply,
    StepContinue,
    StepYes,
    StepNo,
    StepCancel,
    StepNone,
}

/// <summary>One transcript row. Text is empty for kinds the view localizes (sensitive and step echoes).</summary>
public sealed record AskOpenClawEntry(
    long Id, AskOpenClawEntryKind Kind, string Text, bool IsHistory, bool OutcomeUnknown = false, bool NotSent = false);

public enum AskOpenClawPhase
{
    /// <summary>Connected, but this Gateway or operator cannot use the helper.</summary>
    Unavailable,
    Disconnected,
    Loading,
    Thinking,
    Ready,
    NeedsRetry,
}

public enum AskOpenClawNotice
{
    None,
    AiUnavailable,
    ReplyUnknown,
    NotSent,
    Failed,
    SessionRestarted,
}

public enum AskOpenClawFailureOperation
{
    None,
    Action,
    LoadHistory,
    StartConversation,
    RejoinConversation,
}

public enum AskOpenClawActionKind
{
    OpenAgent,
    Exit,
    ModelAccounts,
}

public sealed record AskOpenClawPendingAction(AskOpenClawActionKind Kind, string? AgentId, bool HatchDraft);

public sealed record AskOpenClawSnapshot(
    IReadOnlyList<AskOpenClawEntry> Entries,
    AskOpenClawPhase Phase,
    AskOpenClawNotice Notice,
    SystemAgentChatStep? Step,
    SystemAgentChatQuestion? Question,
    bool InputEnabled,
    bool SensitiveInput,
    bool StepUnsupported,
    bool CanCancelStep,
    bool CanRetry,
    string Draft,
    int DraftRevision)
{
    public AskOpenClawFailureOperation FailureOperation { get; init; }
}

public sealed class AskOpenClawConversation
{
    /// <summary>Gateway logbook marker for a masked sensitive user turn (openclaw src/system-agent/chat-engine.ts).</summary>
    public const string RedactedSecretMarker = "<redacted secret>";
    public const string SessionIdPrefix = "windows-companion-";

    private enum SyncNeed
    {
        None,
        /// <summary>First load: history, then welcome.</summary>
        Initial,
        /// <summary>History only (idle reconnect, or a rejoin whose history read failed).</summary>
        Refresh,
        /// <summary>After an abandoned turn: input-free welcome, then history.</summary>
        Rejoin,
        /// <summary>Welcome only (AI retry or a restarted session).</summary>
        Welcome,
    }

    private sealed record TurnPlan(
        SystemAgentChatRequest Request,
        AskOpenClawEntryKind Kind,
        string Display,
        string? RestoreDraft,
        bool ConsumesDraft,
        string? TextStepId,
        string? TextValue);

    private readonly object _gate = new();
    private readonly Func<IOperatorGatewayClient?> _client;
    private readonly Func<string> _scope;
    private readonly Func<string> _newSessionId;

    private List<AskOpenClawEntry> _entries = [];
    private string? _scopeKey;
    private string _sessionId;
    private long _generation;
    private long _nextEntryId;
    private (IOperatorGatewayClient Client, long Epoch)? _lastConnection;
    private bool _activated;
    private bool _busy;
    private bool _thinking;
    private bool _syncFailed;
    private bool _invalidatedOnce;
    private SyncNeed _sync = SyncNeed.Initial;
    private SystemAgentChatResult? _deferredReply;
    private AskOpenClawNotice _notice;
    private AskOpenClawFailureOperation _failureOperation;
    private SystemAgentChatStep? _step;
    private SystemAgentChatQuestion? _question;
    private bool _sensitive;
    private string _draft = string.Empty;
    private int _draftRevision;
    // A refused turn whose text went back to the draft but has not reached the composer yet.
    private AskOpenClawEntry? _unshownTurn;
    private AskOpenClawPendingAction? _pendingAction;

    public AskOpenClawConversation(
        Func<IOperatorGatewayClient?> client,
        Func<string> gatewayScope,
        Func<string>? newSessionId = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _scope = gatewayScope ?? throw new ArgumentNullException(nameof(gatewayScope));
        _newSessionId = newSessionId ?? (() => SessionIdPrefix + Guid.NewGuid().ToString("N"));
        _sessionId = _newSessionId();
    }

    public event EventHandler? Changed;

    /// <summary>The current helper session id (for tests and diagnostics; never logged with content).</summary>
    public string SessionId
    {
        get { lock (_gate) return _sessionId; }
    }

    public AskOpenClawSnapshot Snapshot()
    {
        lock (_gate)
        {
            ResetIfScopeChangedLocked();
            var client = _client();
            var connected = client?.IsConnectedToGateway == true;
            var available = client is not null && SystemAgentChatClient.IsAvailable(client);
            var phase = !connected ? AskOpenClawPhase.Disconnected
                : !available ? AskOpenClawPhase.Unavailable
                : _thinking ? AskOpenClawPhase.Thinking
                : _syncFailed ? AskOpenClawPhase.NeedsRetry
                : _busy || _sync != SyncNeed.None ? AskOpenClawPhase.Loading
                : AskOpenClawPhase.Ready;
            var unsupported = _step?.Kind == SystemAgentChatStepKind.Unknown;
            return new AskOpenClawSnapshot(
                _entries.ToArray(),
                phase,
                _notice,
                _step,
                _step is null ? _question : null,
                phase == AskOpenClawPhase.Ready && AcceptsTextLocked(),
                _sensitive,
                unsupported,
                _step is not null && available && SystemAgentChatClient.CanCancelWizard(client!),
                available && _syncFailed && !_busy,
                _draft,
                _draftRevision)
            {
                FailureOperation = _failureOperation,
            };
        }
    }

    /// <summary>Returns and clears the navigation the last reply asked for (open agent, exit, model accounts).</summary>
    public AskOpenClawPendingAction? TakePendingAction()
    {
        lock (_gate)
        {
            var action = _pendingAction;
            _pendingAction = null;
            return action;
        }
    }

    /// <summary>
    /// Keeps the composer draft across tab switches. Sensitive text is never stored.
    /// <paramref name="seenRevision"/> is the last draft revision the composer applied. If a refused
    /// turn's text was restored after that, the composer has not shown it yet: its own clear is ignored,
    /// and newer typing keeps the refused text as a Not sent row. A composer that still holds the
    /// refused text (its send was rejected before the text was cleared) has shown it.
    /// </summary>
    public void UpdateDraft(string text, int seenRevision)
    {
        text ??= string.Empty;
        var added = false;
        lock (_gate)
        {
            if (_sensitive)
                return;
            if (_unshownTurn is { } turn
                && seenRevision != _draftRevision
                && !string.Equals(ChatComposerSubmissionPolicy.NormalizeMessage(text), _draft, StringComparison.Ordinal))
            {
                if (text.Length == 0)
                    return;
                _entries = [.. _entries, turn with { NotSent = true }];
                added = true;
            }
            _unshownTurn = null;
            _draft = text;
        }
        if (added)
            RaiseChanged();
    }

    /// <summary>Starts (or resumes) loading when the tab is shown.</summary>
    public Task ActivateAsync()
    {
        lock (_gate)
        {
            ResetIfScopeChangedLocked();
            _activated = true;
        }
        return SyncAsync();
    }

    /// <summary>Call on connection changes; activate the conversation when its helper is still visible.</summary>
    public Task OnConnectionChangedAsync(bool helperIsVisible = false)
    {
        lock (_gate)
        {
            ResetIfScopeChangedLocked();
            if (helperIsVisible)
                _activated = true;
            var client = _client();
            long? epoch = client is not null && SystemAgentChatClient.IsAvailable(client)
                ? client.SessionMutationConnectionEpoch
                : null;
            if (epoch is null)
            {
                if (_activated && _sync == SyncNeed.None)
                    _sync = ReconnectSyncLocked();
            }
            else if (_lastConnection is not { } last || !ReferenceEquals(last.Client, client) || last.Epoch != epoch)
            {
                // Epochs count per client instance, so a replaced client is a new connection too.
                if (_lastConnection is not null && _activated && _sync == SyncNeed.None)
                    _sync = ReconnectSyncLocked();
                // A new connection earns one fresh attempt at a failed sync.
                _syncFailed = false;
                _lastConnection = (client!, epoch.Value);
            }
        }
        RaiseChanged();
        return SyncAsync();
    }

    /// <summary>Retries the failed load or rejoin. Never resends a user turn.</summary>
    public Task RetryAsync()
    {
        lock (_gate)
        {
            if (!_syncFailed || _busy)
                return Task.CompletedTask;
            _syncFailed = false;
            ClearSyncNoticeLocked();
        }
        RaiseChanged();
        return SyncAsync();
    }

    /// <summary>Sends composer text: a free-text message, or the answer to a live text step.</summary>
    public Task<bool> SendMessageAsync(string text) => SendTurnAsync(() =>
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (_step is { Kind: SystemAgentChatStepKind.Text } step)
        {
            var sensitive = _sensitive || step.Sensitive;
            var value = sensitive ? text : text.Trim();
            return new TurnPlan(
                SystemAgentChatRequest.ForWizardAnswer(_sessionId, step.Id, JsonValue.Create(value)),
                sensitive ? AskOpenClawEntryKind.SensitiveReply : AskOpenClawEntryKind.User,
                sensitive ? string.Empty : value,
                sensitive ? null : value,
                ConsumesDraft: true,
                sensitive ? null : step.Id,
                sensitive ? null : value);
        }
        if (_step is not null || _question is { AllowsFreeText: false })
            return null;
        var message = _sensitive ? text : text.Trim();
        // The request and a restored draft keep the trimmed text; only the transcript echo is masked.
        return new TurnPlan(
            SystemAgentChatRequest.ForMessage(_sessionId, message),
            _sensitive ? AskOpenClawEntryKind.SensitiveReply : AskOpenClawEntryKind.User,
            _sensitive ? string.Empty : RedactConfigSetEcho(message),
            _sensitive ? null : message,
            ConsumesDraft: true,
            null,
            null);
    });

    /// <summary>Answers a question card with one of its options; the option's reply is sent as the message.</summary>
    public Task<bool> AnswerQuestionAsync(string questionId, SystemAgentChatQuestionOption option) => SendTurnAsync(() =>
        _step is null && _question is { } question && question.Id == questionId && question.Options.Contains(option)
            ? Plan(SystemAgentChatRequest.ForMessage(_sessionId, option.Reply), AskOpenClawEntryKind.User, option.Label)
            : null);

    /// <summary>Acknowledges a note, progress or action step (no value is sent).</summary>
    public Task<bool> ContinueStepAsync(string stepId) => SendTurnAsync(() =>
        LiveStep(stepId, SystemAgentChatStepKind.Note, SystemAgentChatStepKind.Progress, SystemAgentChatStepKind.Action) is { } step
            ? Plan(SystemAgentChatRequest.ForWizardContinue(_sessionId, step.Id), AskOpenClawEntryKind.StepContinue, string.Empty)
            : null);

    public Task<bool> ConfirmStepAsync(string stepId, bool value) => SendTurnAsync(() =>
        LiveStep(stepId, SystemAgentChatStepKind.Confirm) is { } step
            ? Plan(
                SystemAgentChatRequest.ForWizardAnswer(_sessionId, step.Id, JsonValue.Create(value)),
                value ? AskOpenClawEntryKind.StepYes : AskOpenClawEntryKind.StepNo,
                string.Empty)
            : null);

    public Task<bool> SelectStepAsync(string stepId, SystemAgentChatStepOption option) => SendTurnAsync(() =>
        LiveStep(stepId, SystemAgentChatStepKind.Select) is { } step && step.Options.Contains(option)
            ? Plan(
                SystemAgentChatRequest.ForWizardAnswer(_sessionId, step.Id, ToNode(option.Value)),
                AskOpenClawEntryKind.User,
                option.Label)
            : null);

    public Task<bool> SelectManyStepAsync(string stepId, IReadOnlyList<SystemAgentChatStepOption> options) => SendTurnAsync(() =>
    {
        if (LiveStep(stepId, SystemAgentChatStepKind.MultiSelect) is not { } step ||
            options.Any(option => !step.Options.Contains(option)))
        {
            return null;
        }
        var values = new JsonArray(options.Select(option => ToNode(option.Value)).ToArray());
        return options.Count == 0
            ? Plan(SystemAgentChatRequest.ForWizardAnswer(_sessionId, step.Id, values), AskOpenClawEntryKind.StepNone, string.Empty)
            : Plan(
                SystemAgentChatRequest.ForWizardAnswer(_sessionId, step.Id, values),
                AskOpenClawEntryKind.User,
                string.Join(", ", options.Select(option => option.Label)));
    });

    /// <summary>The option indexes a multi-select step starts with: the options its <c>initialValue</c> lists.</summary>
    public static int[] InitialPicks(SystemAgentChatStep? step) =>
        step is { Kind: SystemAgentChatStepKind.MultiSelect, InitialValue: { ValueKind: JsonValueKind.Array } initial }
            ? Enumerable.Range(0, step.Options.Count)
                .Where(index => initial.EnumerateArray().Any(value => JsonElement.DeepEquals(value, step.Options[index].Value)))
                .ToArray()
            : [];

    /// <summary>Cancels the live wizard step. Only offered when the Gateway advertises wizard cancel.</summary>
    public Task<bool> CancelStepAsync(string stepId) => SendTurnAsync(() =>
        _step is { } step && step.Id == stepId && _client() is { } client && SystemAgentChatClient.CanCancelWizard(client)
            ? Plan(SystemAgentChatRequest.ForWizardCancel(_sessionId, step.Id), AskOpenClawEntryKind.StepCancel, string.Empty)
            : null);

    private SystemAgentChatStep? LiveStep(string stepId, params SystemAgentChatStepKind[] kinds) =>
        _step is { } step && step.Id == stepId && kinds.Contains(step.Kind) ? step : null;

    /// <summary>
    /// A typed <c>config set</c> may carry a secret in its value or, when mistyped, in its path, so the
    /// local echo hides both. This is deliberately stricter than the Gateway logbook. U+FEFF counts as a
    /// separator because the Gateway parser treats it as white space and .NET does not.
    /// </summary>
    private static string RedactConfigSetEcho(string message) =>
        ConfigSetCommand.IsMatch(message) ? $"config set {RedactedSecretMarker}" : message;

    private static readonly Regex ConfigSetCommand = new(
        @"^[\s\uFEFF]*(?:config[\s\uFEFF]+set|set[\s\uFEFF]+config)[\s\uFEFF]+[^\s\uFEFF]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private TurnPlan Plan(SystemAgentChatRequest request, AskOpenClawEntryKind kind, string display) =>
        _sensitive
            ? new TurnPlan(request, AskOpenClawEntryKind.SensitiveReply, string.Empty, null, false, null, null)
            : new TurnPlan(request, kind, display, null, false, null, null);

    private static JsonNode? ToNode(JsonElement value) => JsonNode.Parse(value.GetRawText());

    private async Task<bool> SendTurnAsync(Func<TurnPlan?> planLocked)
    {
        long generation;
        long epoch;
        IOperatorGatewayClient client;
        TurnPlan plan;
        AskOpenClawEntry entry;
        lock (_gate)
        {
            ResetIfScopeChangedLocked();
            if (_busy || _sync != SyncNeed.None || _syncFailed ||
                !TryCaptureLocked(out client, out epoch) ||
                planLocked() is not { } planned)
            {
                return false;
            }
            plan = planned;
            generation = _generation;
            entry = AddEntryLocked(plan.Kind, plan.Display, isHistory: false);
            if (plan.ConsumesDraft)
                SetDraftLocked(string.Empty);
            _busy = true;
            _thinking = true;
            _notice = AskOpenClawNotice.None;
            _failureOperation = AskOpenClawFailureOperation.None;
        }
        RaiseChanged();

        var sent = false;
        try
        {
            var result = await new SystemAgentChatClient(client).SendAsync(plan.Request, epoch).ConfigureAwait(false);
            lock (_gate)
            {
                if (generation != _generation)
                    return false;
                _busy = false;
                _thinking = false;
                _invalidatedOnce = false;
                ApplyResultLocked(result, plan.TextStepId, plan.TextValue);
                sent = true;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (generation != _generation)
                    return false;
                _busy = false;
                _thinking = false;
                HandleSendFailureLocked(ex, entry, plan);
            }
        }
        RaiseChanged();
        // Runs any rejoin or restart the failure asked for, or a refresh requested by a reconnect mid-turn.
        await SyncAsync().ConfigureAwait(false);
        return sent;
    }

    /// <summary>Maps a failed turn. Any rejoin or restart it schedules runs from the sync loop.</summary>
    private void HandleSendFailureLocked(Exception ex, AskOpenClawEntry entry, TurnPlan plan)
    {
        var detail = GatewayRequestErrors.DetailCode(ex);
        if (ex is NotSupportedException or GatewayRequestNotSentException)
        {
            // Nothing was transmitted: undo the optimistic row and give the text back.
            ReturnUnsentTurnLocked(entry, plan);
            _notice = AskOpenClawNotice.NotSent;
            _failureOperation = AskOpenClawFailureOperation.None;
        }
        else if (detail == GatewayRequestErrors.SystemAgentInferenceUnavailable)
        {
            // The Gateway checks inference before it creates a session, so this turn never ran.
            ReturnUnsentTurnLocked(entry, plan);
            _notice = AskOpenClawNotice.AiUnavailable;
            _failureOperation = AskOpenClawFailureOperation.None;
            _sync = SyncNeed.Welcome;
            _syncFailed = true;
        }
        else if (detail == GatewayRequestErrors.SystemAgentSessionInvalidated)
        {
            // The session is gone. INVALID_REQUEST refused the turn before it ran, so the user may resend it.
            // UNAVAILABLE ends a turn that may already have applied changes, so keep it and never offer it again.
            var mayHaveRun = GatewayRequestErrors.Code(ex) == "UNAVAILABLE";
            if (mayHaveRun)
                MarkOutcomeUnknownLocked(entry);
            else
                ReturnUnsentTurnLocked(entry, plan);
            if (RestartSessionLocked(notify: true) && mayHaveRun)
                _notice = AskOpenClawNotice.ReplyUnknown;
        }
        else if (ex is GatewayRequestOutcomeUnknownException || GatewayRequestErrors.Code(ex) == "UNAVAILABLE")
        {
            // The turn may have run: plain UNAVAILABLE can follow a completed turn. Keep the row,
            // never resend, and re-read the live state.
            MarkOutcomeUnknownLocked(entry);
            _notice = AskOpenClawNotice.ReplyUnknown;
            _failureOperation = AskOpenClawFailureOperation.None;
            ClearLiveControlsLocked();
        }
        else
        {
            // The Gateway refused the turn (for example a stale step answer) or sent a malformed reply.
            // INVALID_REQUEST refuses before the turn runs, so its text goes back to the composer.
            // Hide the controls that produced it and rejoin without input so the current step is shown.
            if (GatewayRequestErrors.Code(ex) == "INVALID_REQUEST")
                ReturnUnsentTurnLocked(entry, plan);
            _notice = AskOpenClawNotice.Failed;
            _failureOperation = AskOpenClawFailureOperation.Action;
            ClearLiveControlsLocked();
        }
    }

    /// <summary>The previous step or question may be stale; hide it until an input-free rejoin restores it.</summary>
    private void ClearLiveControlsLocked()
    {
        _step = null;
        _question = null;
        _deferredReply = null;
        _sync = SyncNeed.Rejoin;
    }

    /// <summary>The session is gone: mint a new id and start it with a welcome, once. A second loss needs Retry.</summary>
    private bool RestartSessionLocked(bool notify)
    {
        _sessionId = _newSessionId();
        _step = null;
        _question = null;
        _sensitive = false;
        _deferredReply = null;
        _sync = SyncNeed.Welcome;
        if (_invalidatedOnce)
        {
            _notice = AskOpenClawNotice.Failed;
            _failureOperation = AskOpenClawFailureOperation.StartConversation;
            _syncFailed = true;
            return false;
        }
        _invalidatedOnce = true;
        if (notify)
            _notice = AskOpenClawNotice.SessionRestarted;
        return true;
    }

    private async Task SyncAsync()
    {
        while (true)
        {
            SyncNeed need;
            long generation;
            long epoch;
            string sessionId;
            IOperatorGatewayClient client;
            lock (_gate)
            {
                ResetIfScopeChangedLocked();
                if (_busy || !_activated || _sync == SyncNeed.None || _syncFailed ||
                    !TryCaptureLocked(out client, out epoch))
                {
                    return;
                }
                need = _sync;
                generation = _generation;
                sessionId = _sessionId;
                _busy = true;
                _lastConnection ??= (client, epoch);
            }
            RaiseChanged();

            bool again;
            var chat = new SystemAgentChatClient(client);
            var failureOperation = AskOpenClawFailureOperation.None;
            try
            {
                if (need is SyncNeed.Initial or SyncNeed.Refresh)
                {
                    failureOperation = AskOpenClawFailureOperation.LoadHistory;
                    var history = await chat.ReadHistoryAsync(epoch).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (generation != _generation)
                            return;
                        ReplaceHistoryLocked(history);
                        if (need == SyncNeed.Refresh)
                        {
                            if (_deferredReply is { } deferred)
                                ApplyResultLocked(deferred, null, null);
                            _deferredReply = null;
                            _sync = SyncNeed.None;
                        }
                        else
                        {
                            _sync = SyncNeed.Welcome;
                        }
                    }
                    RaiseChanged();
                }

                if (need is SyncNeed.Initial or SyncNeed.Welcome or SyncNeed.Rejoin)
                {
                    failureOperation = need == SyncNeed.Rejoin
                        ? AskOpenClawFailureOperation.RejoinConversation
                        : AskOpenClawFailureOperation.StartConversation;
                    var result = await chat.SendAsync(SystemAgentChatRequest.Welcome(sessionId), epoch).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (generation != _generation)
                            return;
                        _invalidatedOnce = false;
                        if (need == SyncNeed.Rejoin)
                        {
                            // Settle the live control first; append the reply below refreshed history.
                            _deferredReply = result;
                            _sync = SyncNeed.Refresh;
                        }
                        else
                        {
                            ApplyResultLocked(result, null, null);
                            _sync = SyncNeed.None;
                        }
                    }
                }

                lock (_gate)
                {
                    if (generation != _generation)
                        return;
                    _busy = false;
                    // A settled sync (including one a reconnect finished) ends its own failure notice;
                    // a refused action keeps explaining itself until the next send.
                    if (_sync == SyncNeed.None && _failureOperation != AskOpenClawFailureOperation.Action)
                        ClearSyncNoticeLocked();
                    again = _sync != SyncNeed.None;
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (generation != _generation)
                        return;
                    _busy = false;
                    again = HandleSyncFailureLocked(ex, failureOperation);
                }
            }
            RaiseChanged();
            if (!again)
                return;
        }
    }

    /// <summary>Maps a failed load or rejoin. Returns true when the sync loop should run again immediately.</summary>
    private bool HandleSyncFailureLocked(Exception ex, AskOpenClawFailureOperation operation)
    {
        var detail = GatewayRequestErrors.DetailCode(ex);
        if (detail == GatewayRequestErrors.SystemAgentSessionInvalidated)
        {
            // Only the input-free welcome can see this; retry it once with a new id (a rejoin still
            // needs its history refresh afterwards).
            var rejoin = _sync == SyncNeed.Rejoin;
            var restarted = RestartSessionLocked(notify: false);
            if (rejoin)
                _sync = SyncNeed.Rejoin;
            return restarted;
        }
        // Set up AI outranks ReplyUnknown; the row's own marker keeps that turn's uncertainty.
        if (detail == GatewayRequestErrors.SystemAgentInferenceUnavailable)
        {
            _notice = AskOpenClawNotice.AiUnavailable;
            _failureOperation = AskOpenClawFailureOperation.None;
        }
        else
        {
            if (!IsConnectionLoss(ex) && _notice != AskOpenClawNotice.ReplyUnknown)
                _notice = AskOpenClawNotice.Failed;
            _failureOperation = operation;
        }
        // A lost connection retries on the next connection epoch; anything else waits for Retry.
        _syncFailed = true;
        return false;
    }

    private static bool IsConnectionLoss(Exception ex) =>
        ex is GatewayRequestNotSentException or
            GatewayRequestOutcomeUnknownException { Reason: GatewayRequestOutcomeUnknownReason.ConnectionLost };

    private void ClearSyncNoticeLocked()
    {
        if (_notice is AskOpenClawNotice.AiUnavailable or AskOpenClawNotice.Failed)
            _notice = AskOpenClawNotice.None;
        _failureOperation = AskOpenClawFailureOperation.None;
    }

    private void ApplyResultLocked(SystemAgentChatResult result, string? answeredTextStepId, string? answeredText)
    {
        if (!string.IsNullOrWhiteSpace(result.Reply))
            AddEntryLocked(AskOpenClawEntryKind.Assistant, result.Reply, isHistory: false);
        _step = result.Step;
        _question = result.Step is null ? result.Question : null;
        _sensitive = result.Sensitive;
        if (_sensitive)
        {
            SetDraftLocked(string.Empty);
        }
        else if (result.Step is { Kind: SystemAgentChatStepKind.Text } textStep)
        {
            // A rejected text answer comes back as the same step; keep what the user typed.
            if (answeredText is not null && answeredTextStepId == textStep.Id)
                SetDraftLocked(answeredText);
            else if (_draft.Length == 0 && textStep.InitialValue is { ValueKind: JsonValueKind.String } initial)
                SetDraftLocked(initial.GetString() ?? string.Empty);
        }

        if (result.OpensModelAccounts)
            _pendingAction = new AskOpenClawPendingAction(AskOpenClawActionKind.ModelAccounts, null, false);
        else if (result.Action == SystemAgentChatAction.OpenAgent)
            _pendingAction = new AskOpenClawPendingAction(AskOpenClawActionKind.OpenAgent, result.AgentId, result.HatchDraft);
        else if (result.Action == SystemAgentChatAction.Exit)
            _pendingAction = new AskOpenClawPendingAction(AskOpenClawActionKind.Exit, null, false);
    }

    private void ReplaceHistoryLocked(IReadOnlyList<SystemAgentChatHistoryTurn> turns)
    {
        var unconfirmedEntries = _entries.Where(entry => entry.OutcomeUnknown || entry.NotSent).ToArray();
        var entries = new List<AskOpenClawEntry>(turns.Count);
        foreach (var turn in turns)
        {
            var redacted = turn.FromUser && string.Equals(turn.Text.Trim(), RedactedSecretMarker, StringComparison.Ordinal);
            entries.Add(new AskOpenClawEntry(
                ++_nextEntryId,
                redacted ? AskOpenClawEntryKind.SensitiveReply
                    : turn.FromUser ? AskOpenClawEntryKind.User
                    : AskOpenClawEntryKind.Assistant,
                redacted ? string.Empty : turn.Text,
                IsHistory: true));
        }
        // History has no request identity, so preserve uncertain rows even if they duplicate a logbook turn.
        // Refused rows are not in history; keep them so their text is not lost.
        entries.AddRange(unconfirmedEntries);
        _entries = entries;
    }

    private void MarkOutcomeUnknownLocked(AskOpenClawEntry entry) => ReplaceEntryLocked(entry with { OutcomeUnknown = true });

    private void ReplaceEntryLocked(AskOpenClawEntry entry)
    {
        var index = _entries.FindIndex(candidate => candidate.Id == entry.Id);
        if (index >= 0)
            _entries[index] = entry;
    }

    /// <summary>A live step or question came from the old connection; rejoin re-reads it before input is trusted.</summary>
    private SyncNeed ReconnectSyncLocked() =>
        _step is not null || _question is not null ? SyncNeed.Rejoin : SyncNeed.Refresh;

    private bool AcceptsTextLocked() =>
        _step is null
            ? _question is null || _question.AllowsFreeText
            : _step.Kind == SystemAgentChatStepKind.Text;

    private bool TryCaptureLocked(out IOperatorGatewayClient client, out long epoch)
    {
        client = _client()!;
        epoch = 0;
        if (client is null || !SystemAgentChatClient.IsAvailable(client) ||
            client.SessionMutationConnectionEpoch is not { } current)
        {
            return false;
        }
        epoch = current;
        return true;
    }

    private void ResetIfScopeChangedLocked()
    {
        var scope = _scope();
        if (string.Equals(scope, _scopeKey, StringComparison.Ordinal))
            return;
        var first = _scopeKey is null;
        _scopeKey = scope;
        if (first)
            return;
        _generation++;
        _sessionId = _newSessionId();
        _entries = [];
        _activated = false;
        _busy = false;
        _thinking = false;
        _syncFailed = false;
        _invalidatedOnce = false;
        _sync = SyncNeed.Initial;
        _deferredReply = null;
        _notice = AskOpenClawNotice.None;
        _failureOperation = AskOpenClawFailureOperation.None;
        _step = null;
        _question = null;
        _sensitive = false;
        _pendingAction = null;
        _lastConnection = null;
        SetDraftLocked(string.Empty);
    }

    private AskOpenClawEntry AddEntryLocked(AskOpenClawEntryKind kind, string text, bool isHistory)
    {
        var entry = new AskOpenClawEntry(++_nextEntryId, kind, text, isHistory);
        _entries = [.. _entries, entry];
        return entry;
    }

    /// <summary>
    /// Undoes a refused turn. Its text goes back to an empty draft; if the draft already holds newer
    /// text, the row stays marked Not sent so neither text is lost. A refused masked <c>config set</c>
    /// keeps only its masked echo in that case.
    /// </summary>
    private void ReturnUnsentTurnLocked(AskOpenClawEntry entry, TurnPlan plan)
    {
        if (plan.RestoreDraft is not null && _draft.Length > 0)
        {
            ReplaceEntryLocked(entry with { NotSent = true });
            return;
        }
        _entries.RemoveAll(existing => existing.Id == entry.Id);
        if (plan.RestoreDraft is { } text)
        {
            SetDraftLocked(text);
            _unshownTurn = entry;
        }
    }

    private void SetDraftLocked(string text)
    {
        _draft = text;
        _draftRevision++;
        _unshownTurn = null;
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
