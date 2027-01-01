using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Chat;

/// <summary>
/// Focused workflow orchestrator for the composer. It owns send/lifecycle/stop/reset
/// confirmation/queue cancel/model set-clear/thinking/catalog/attachment ingress-
/// remove/paste-image/voice operation cancellation and IDs, executed over the narrow
/// <see cref="IChatComposerRuntimePort"/> and <see cref="ChatComposerHostActions"/>
/// ports. It reuses <see cref="ChatComposerSubmissionPolicy"/>,
/// <see cref="ReactorSlashCommandController"/> (through the view model), and
/// <see cref="ChatLifecycleCommandParser"/>/<see cref="ChatLifecycleCommandDispatcher"/>/
/// <see cref="ChatLifecycleCommandExecutionPolicy"/> exactly as the pre-D2 root did.
/// </summary>
/// <remarks>
/// Never writes a named control, builds XAML, owns a popup instance, or calls
/// <c>Application.Current</c>. D1 remains authoritative for send admission, queue
/// mechanics, reset/history state, and permission identity; this controller only
/// converts operation outcomes into typed results applied to the view model.
/// </remarks>
internal sealed partial class ChatComposerController : IDisposable
{
    private readonly record struct ModelCatalogRequestKey(
        string? SessionKey,
        string? Model,
        string? Provider,
        string? AgentId,
        long Revision);

    private readonly ChatComposerViewModel _vm;
    private readonly IChatComposerRuntimePort _port;
    private readonly ChatComposerHostActions _hostActions;
    private readonly ChatPlacementController? _placement;
    private readonly Dictionary<string, ChatDraft> _drafts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _discardedSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sessionDiscardRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sendOperations = new(StringComparer.Ordinal);
    internal event Action? DraftChanged;

    internal void RegisterDraft(ChatDraft draft) => _drafts.TryAdd(draft.Key, draft);
    internal ChatDraft? FindDraft(string? key) =>
        key is not null ? _drafts.GetValueOrDefault(key) : null;
    internal bool HasUnsentComposerContent =>
        _vm.HasUnsentConversationContent || HasActiveSendOperation;
    private readonly object _operationGate = new();

    /// <summary>Canceled and disposed exactly once, in <see cref="Dispose"/>. Never
    /// read directly after construction — see <see cref="_lifetimeToken"/>, which is
    /// the only thing every port call actually uses.</summary>
    private readonly CancellationTokenSource _lifetimeCts = new();

    /// <summary>The single <see cref="CancellationToken"/> captured once, in the
    /// constructor, and reused for every send/stop/queue-cancel/model/thinking/
    /// catalog port call. <see cref="CancellationTokenSource.Token"/>'s getter
    /// throws <see cref="ObjectDisposedException"/> once the source is disposed;
    /// a pre-captured token remains usable (and, post-dispose, correctly
    /// canceled) for cancellation checks/registration, so capturing it once here
    /// avoids ever re-reading the getter after construction.</summary>
    private readonly CancellationToken _lifetimeToken;

    private Action<string>? _selectedSessionHandoff;
    private CancellationTokenSource? _voiceCancellation;
    private CancellationTokenSource? _pasteCancellation;
#pragma warning disable CS0169 // Consumed only by the WinRT paste partial (ChatComposerControllerClipboard.cs),
                               // which is not linked into the pure net10.0 OpenClaw.Tray.Tests project.
    private int _pasteOperation;
#pragma warning restore CS0169
    private int _voiceOperation;
    private int _voiceStopOperation;
    private bool _composerVisible = true;
    private long _nextSendOperation;
    private int _modelCatalogOperation;
    private ModelCatalogRequestKey? _modelCatalogRequestKey;
    private int _generation;
    private long _selectionRevision;

    private volatile bool _disposed;

#if OPENCLAW_TRAY_TESTS
    /// <summary>Test-only synchronization seam invoked in <see cref="SendCoreAsync"/>
    /// after its entry disposed check, before any port call.</summary>
    internal Func<Task>? TestOnlyAfterEntryBeforePortInvocation;

    /// <summary>Test-only synchronization seam invoked at the start of
    /// <see cref="FireAndForget"/>, before its eager synchronous port call.</summary>
    internal Action? TestOnlyBeforeFireAndForgetSynchronousInvocation;

    /// <summary>Test-only synchronization seam invoked after voice's cheap entry
    /// checks and before operation registration.</summary>
    internal Action? TestOnlyBeforeVoiceRegistration;

    /// <summary>Test-only observation seam invoked after a registered voice
    /// operation releases its cancellation source.</summary>
    internal Action? TestOnlyVoiceOperationCleanedUp;

    /// <summary>Test-only contention probe that must acquire the same operation
    /// gate used by registration and disposal.</summary>
    internal void TestOnlyProbeOperationGate()
    {
        lock (_operationGate) { }
    }
#endif

    public ChatComposerController(
        ChatComposerViewModel viewModel,
        IChatComposerRuntimePort port,
        ChatComposerHostActions hostActions,
        ChatPlacementController? placement = null)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _port = port ?? throw new ArgumentNullException(nameof(port));
        _hostActions = hostActions ?? throw new ArgumentNullException(nameof(hostActions));
        _placement = placement;
        _lifetimeToken = _lifetimeCts.Token;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_disposed)
            _hostActions.ComposerChanged?.Invoke();
    }
    /// <summary>Binds the root's session-selection handoff exactly once. Safe to call
    /// on every render: it is a no-op once bound, since the underlying closure is
    /// stable for the lifetime of the mounted root. No-ops after disposal.</summary>
    public void BindSelectionHandoff(Action<string> handoff)
    {
        if (_disposed)
            return;

        _selectedSessionHandoff ??= handoff;
    }

    /// <summary>Exposed for disposal characterization tests.</summary>
    internal bool IsDisposed => _disposed;
    internal bool IsSendInProgress =>
        _vm.Inputs is { } inputs && IsSessionSendInProgress(inputs.CurrentThread.Id);

    private bool HasActiveSendOperation
    {
        get { lock (_operationGate) return _sendOperations.Count > 0; }
    }

    private bool IsSessionSendInProgress(string sessionKey)
    {
        lock (_operationGate)
            return _sendOperations.ContainsKey(sessionKey);
    }

    private bool IsSendOperationCurrent(string sessionKey, long operation)
    {
        lock (_operationGate)
            return _sendOperations.TryGetValue(sessionKey, out var current) && current == operation;
    }

    private bool TryBeginSendOperation(string sessionKey, out long operation)
    {
        lock (_operationGate)
        {
            if (_disposed || _sendOperations.ContainsKey(sessionKey))
            {
                operation = 0;
                return false;
            }

            operation = ++_nextSendOperation;
            _sendOperations.Add(sessionKey, operation);
        }

        try
        {
            _vm.SetSending(sessionKey, operation, true);
            return true;
        }
        catch
        {
            lock (_operationGate)
                _sendOperations.Remove(sessionKey);
            throw;
        }
    }

    private void EndSendOperation(string sessionKey, long operation)
    {
        var ended = false;
        lock (_operationGate)
        {
            if (_sendOperations.TryGetValue(sessionKey, out var current) && current == operation)
            {
                _sendOperations.Remove(sessionKey);
                ended = true;
            }
        }

        if (ended && !_disposed)
            _vm.SetSending(sessionKey, operation, false);
    }

    internal void DiscardConversationDraft(string sessionKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionKey);
        lock (_operationGate)
        {
            _discardedSessions.Add(sessionKey);
            _sessionDiscardRevisions[sessionKey] = _sessionDiscardRevisions.GetValueOrDefault(sessionKey) + 1;
        }
        var materializedDraft = _drafts.Values.FirstOrDefault(draft =>
            !string.Equals(draft.Key, sessionKey, StringComparison.Ordinal) &&
            string.Equals(draft.GatewaySessionKey, sessionKey, StringComparison.Ordinal));
        if (materializedDraft?.ForgetGatewaySessionKey(sessionKey) == true)
            _vm.DiscardMaterializedSessionDraft(materializedDraft.Key, sessionKey);
        else
            _vm.DiscardConversationDraft(sessionKey);
    }

    internal void AdmitMaterializedSession(string sessionKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionKey);
        lock (_operationGate)
            _discardedSessions.Remove(sessionKey);
    }

    private long GetSessionDiscardRevision(string sessionKey)
    {
        lock (_operationGate)
            return _sessionDiscardRevisions.GetValueOrDefault(sessionKey);
    }

    private bool IsSessionFenceCurrent(string sessionKey, long revision)
    {
        lock (_operationGate)
            return !_discardedSessions.Contains(sessionKey) &&
                _sessionDiscardRevisions.GetValueOrDefault(sessionKey) == revision;
    }

    private bool IsSessionDiscarded(string sessionKey)
    {
        lock (_operationGate)
            return _discardedSessions.Contains(sessionKey);
    }

    internal void InvalidatePendingSessionNavigation() => _selectionRevision++;

    /// <summary>Returns false until the root is ready, or after disposal, so an
    /// external host can retain its initial-selection handoff instead.</summary>
    internal bool TrySelectSession(string threadId)
    {
        if (_disposed || _selectedSessionHandoff is null)
            return false;

        var previousThreadId = _vm.Inputs?.CurrentThread.Id;
        InvalidatePendingSessionNavigation();
        _placement?.NavigateTo(threadId);
        _selectedSessionHandoff(threadId);
        if (_disposed)
            return false;
        _hostActions.SessionSelected?.Invoke(threadId, previousThreadId);
        AdmitMaterializedSession(threadId);
        return true;
    }

    /// <summary>Full composer send workflow: local admission first, snapshot of draft
    /// revision/attachment identities/compose target at operation start, delegate once
    /// to <see cref="SendCoreAsync"/>. Submitted content leaves the composer once the
    /// send is admitted locally, before new-chat preparation or transport, and is
    /// restored on failure without replacing newer edits
    /// or touching another conversation's draft.</summary>
    /// <remarks>Concurrent sends are single-flight per conversation, independent of
    /// the dispatcher-projected busy state.</remarks>
    public async Task<bool> SendAsync()
    {
        if (_disposed)
            return false;
        if (_vm.Inputs is not { } inputs)
            return false;

        var thread = inputs.CurrentThread;
        var draft = _vm.Draft;
        var attachments = _vm.PendingAttachments;
        var message = ChatComposerSubmissionPolicy.NormalizeMessage(draft);
        if ((message.Length == 0 && attachments.Count == 0)
            || _vm.SlashDisplay.IsLoading
            || inputs.ConnectionState != "connected")
        {
            return false;
        }

        var sendOperation = 0L;
        var sendStarted = false;
        var generationAtStart = _generation;
        var accepted = false;
        try
        {
            if (!TryBeginSendOperation(thread.Id, out sendOperation))
                return false;
            sendStarted = true;
            generationAtStart = _generation;
            var submittedRevision = _vm.DraftRevision;
            var submission = _vm.PrepareSubmission(submittedRevision, attachments);
            try
            {
                accepted = await SendCoreAsync(
                    thread.Id, thread.Title, message, attachments, submission.Take).ConfigureAwait(true);
                if (accepted && !_disposed)
                    submission.Take();
                return accepted;
            }
            finally
            {
                if (!_disposed && generationAtStart == _generation &&
                    IsSendOperationCurrent(thread.Id, sendOperation))
                {
                    if (!accepted)
                        submission.Restore();
                }
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[chat] composer send failed: {ex}");
            return false;
        }
        finally
        {
            if (sendStarted)
                EndSendOperation(thread.Id, sendOperation);
        }
    }

    public async Task<bool> SendSuggestionAsync(string threadId, string? displayName, string suggestion)
    {
        if (_disposed || string.IsNullOrWhiteSpace(suggestion) ||
            _vm.Inputs is not { ConnectionState: "connected" } inputs ||
            !string.Equals(inputs.CurrentThread.Id, threadId, StringComparison.Ordinal))
        {
            return false;
        }

        var sendOperation = 0L;
        var sendStarted = false;
        try
        {
            if (!TryBeginSendOperation(threadId, out sendOperation))
                return false;
            sendStarted = true;
            return await SendCoreAsync(
                threadId, displayName, suggestion, Array.Empty<ChatAttachment>()).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[chat] suggestion send failed: {ex}");
            return false;
        }
        finally
        {
            if (sendStarted)
                EndSendOperation(threadId, sendOperation);
        }
    }

    /// <summary>Pure send/lifecycle workflow with no composer draft/attachment state.
    /// Used by the composer send workflow above and directly by the root's welcome-
    /// screen quick-start suggestion, exactly as the pre-D2 root's private
    /// <c>SendAsync</c> helper served both call sites. Fences every resume point
    /// (after the compact enqueue, the reset-confirmation dialog, and the lifecycle
    /// execute/send calls) against a dispose/generation change that happened while
    /// awaiting, so a controller disposed mid-confirmation cannot still execute the
    /// destructive command or hand a stale session key to a torn-down host. No-ops
    /// (returns false without calling the port) if already disposed at entry.</summary>
    public async Task<bool> SendCoreAsync(
        string threadId,
        string? displayName,
        string message,
        IReadOnlyList<ChatAttachment> attachments,
        Action? onAdmitted = null)
    {
        if (_disposed)
            return false;

        var localThreadId = threadId;
        var draft = FindDraft(localThreadId);
        var sessionFences = new Dictionary<string, long>(StringComparer.Ordinal);
        void TrackSessionFence(string? sessionKey)
        {
            if (!string.IsNullOrEmpty(sessionKey) && !sessionFences.ContainsKey(sessionKey))
                sessionFences.Add(sessionKey, GetSessionDiscardRevision(sessionKey));
        }
        void TrackDraftSessionFences()
        {
            if (draft is null)
                return;
            TrackSessionFence(draft.Key);
            TrackSessionFence(draft.GatewaySessionKey);
            TrackSessionFence(draft.TargetKey);
        }
        bool SessionFencesAreCurrent()
        {
            foreach (var fence in sessionFences)
            {
                if (!IsSessionFenceCurrent(fence.Key, fence.Value))
                    return false;
            }
            return true;
        }

        TrackSessionFence(localThreadId);
        TrackDraftSessionFences();

#if OPENCLAW_TRAY_TESTS
        if (TestOnlyAfterEntryBeforePortInvocation is { } hook)
            await hook().ConfigureAwait(true);
#endif

        var generationAtStart = _generation;
        bool StillLive() => !_disposed && generationAtStart == _generation &&
            SessionFencesAreCurrent();
        if (!SessionFencesAreCurrent())
            return false;

        if (draft is not null)
            _placement?.ReportDraftSendStatus(draft.Key, null);
        if (_port.SupportsNativeLifecycle
            && ChatLifecycleCommandParser.TryParse(message, attachments.Count > 0, out var command))
        {
            if (draft is not null)
            {
                _placement?.ReportDraftSendStatus(
                    threadId,
                    LocalizationHelper.GetString("Chat_Draft_LifecycleCommandUnavailable"));
                return false;
            }
            if (ChatLifecycleCommandExecutionPolicy.ShouldQueue(command))
            {
                var queued = await _port.EnqueueCompactCommandAsync(threadId).ConfigureAwait(true);
                return StillLive() && queued;
            }

            if (command == ChatLifecycleCommandKind.Stop)
            {
                await _port.StopResponseAsync(threadId, _lifetimeToken).ConfigureAwait(true);
                return StillLive();
            }

            if (command == ChatLifecycleCommandKind.Reset && _hostActions.ConfirmResetAsync is not null)
            {
                var confirmed = await _hostActions.ConfirmResetAsync(threadId, displayName).ConfigureAwait(true);
                if (!StillLive() || !confirmed)
                    return false;
            }

            if (command == ChatLifecycleCommandKind.New)
                _hostActions.SessionNavigationStarting?.Invoke();
            if (!StillLive())
                return false;

            var selectionRevision = _selectionRevision;
            var result = await _port.ExecuteLifecycleCommandAsync(threadId, command).ConfigureAwait(true);
            if (!StillLive())
                return false;
            if (result.Succeeded && result.NewSessionKey is { } sessionKey &&
                selectionRevision == _selectionRevision)
            {
                _placement?.MarkCreatedSession(sessionKey);
                _hostActions.SessionCreated?.Invoke(sessionKey);
                TrySelectSession(sessionKey);
            }
            return result.Succeeded;
        }

        // The model list may have changed since this effort was chosen. Unknown levels, as after a reconnect, keep the choice.
        if (draft?.ThinkingLevel is { } level && _vm.ThinkingProfile?.Levels?.Any(option => option.Id == level) == false)
        {
            draft.SetThinkingLevel(null);
            DraftChanged?.Invoke();
        }

        using var placementSend = _placement?.BeginSend(threadId);
        if (_placement is not null && placementSend is null)
            return false;
        var requiresPreparation = _placement?.RequiresPreparation == true;
        var requiresSendLease = requiresPreparation || draft is not null;
        var gatewaySessionAlreadyMaterialized = draft?.GatewaySessionKey is not null;
        if (draft?.CreationOutcomeUncertain == true)
        {
            _placement?.ReportDraftCreationResult(threadId, ChatPlacementError.DraftCreationUncertain);
            return false;
        }
        onAdmitted?.Invoke();
        var useGatewayDefaultLocation = !gatewaySessionAlreadyMaterialized &&
            draft is { UsesGatewayDefaultAgent: false } &&
            _placement?.TryUseGatewayDefaultLocation(localThreadId) == true;
        if (gatewaySessionAlreadyMaterialized)
            threadId = draft!.TargetKey;
        if (draft is not null && (draft.UsesGatewayDefaultAgent || useGatewayDefaultLocation))
        {
            if (draft.GatewaySessionKey is null)
            {
                SessionCreateResult result;
                try
                {
                    result = await draft.CreateGatewaySessionOnceAsync(
                        () => draft.UsesGatewayDefaultAgent
                            ? _port.CreateDefaultDraftSessionAsync(CancellationToken.None)
                            : _port.CreateDraftSessionAsync(
                                draft.AgentId ?? throw new InvalidOperationException(
                                    "A Gateway-default location requires an explicit agent."),
                                CancellationToken.None)).ConfigureAwait(true);
                    TrackDraftSessionFences();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"[chat] Gateway-default draft creation failed: {ex}");
                    _placement?.ReportDraftCreationResult(threadId, draft.CreationOutcomeUncertain
                        ? ChatPlacementError.DraftCreationUncertain : ChatPlacementError.DraftCreationFailed);
                    return false;
                }
                if (result.OutcomeUncertain)
                {
                    _placement?.ReportDraftCreationResult(threadId, ChatPlacementError.DraftCreationUncertain);
                    return false;
                }
                if (!result.IsSupported || !result.Ok || string.IsNullOrWhiteSpace(result.Key))
                {
                    _placement?.ReportDraftCreationResult(threadId, ChatPlacementError.DraftCreationFailed);
                    return false;
                }
                if (IsSessionDiscarded(result.Key))
                {
                    DiscardConversationDraft(result.Key);
                    return false;
                }
                if (!StillLive() || placementSend?.IsCurrent == false)
                    return false;
                RecordDraftMaterialized(draft);
                TrackDraftSessionFences();
            }
            threadId = draft.TargetKey;
            TrackSessionFence(threadId);
        }
        if (gatewaySessionAlreadyMaterialized)
        {
            RecordDraftMaterialized(draft!);
            TrackDraftSessionFences();
        }
        if (_placement is not null && !gatewaySessionAlreadyMaterialized)
        {
            var prepared = await _placement.PrepareAsync(threadId, _lifetimeToken).ConfigureAwait(true);
            if (draft?.GatewaySessionKey is not null)
                RecordDraftMaterialized(draft);
            TrackDraftSessionFences();
            if (!prepared || !StillLive() || (requiresSendLease && placementSend?.IsCurrent != true)
                || (requiresPreparation && !_placement.IsCurrent(localThreadId)))
                return false;
        }
        TrackSessionFence(threadId);
        TrackDraftSessionFences();
        if (draft is not null)
        {
            if (_placement is null)
                throw new InvalidOperationException("A new chat requires Gateway location preparation.");
            try
            {
                var optionsRevision = draft.Revision;
                await draft.ApplyOptionsAsync(_port, _lifetimeToken,
                    () => StillLive() && placementSend?.IsCurrent == true).ConfigureAwait(true);
                if (draft.Revision != optionsRevision)
                    throw new InvalidOperationException("Draft options changed during preparation. Send again to apply the current choices.");
                _placement.ReportDraftOptionsResult(draft.Key, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _placement.ReportDraftOptionsResult(draft.Key, ex);
                return false;
            }
            if (!StillLive() || placementSend?.IsCurrent != true)
                return false;
        }
        var sendSelectionRevision = _selectionRevision;
        var sendSessionId = draft is null ? null : _port.GetSessionId(threadId);
        var idempotencyKey = draft?.GetSendIdempotencyKey(
            message,
            attachments,
            sendSessionId);
        if (!SessionFencesAreCurrent())
            return false;
        var sendOutcome = await _port.SendMessageAsync(
            threadId,
            message,
            attachments,
            _lifetimeToken,
            idempotencyKey,
            sendSessionId).ConfigureAwait(true);
        var accepted = sendOutcome == ChatSendOutcome.Accepted;
        if (sendOutcome == ChatSendOutcome.DefinitivelyRejected &&
            draft is not null &&
            idempotencyKey is not null)
            draft.ForgetSendIdempotencyKey(idempotencyKey);
        if (sendOutcome == ChatSendOutcome.Indeterminate &&
            draft is not null &&
            idempotencyKey is not null)
            draft.MarkSendOutcomeUncertain(idempotencyKey);
        if (!accepted && draft is { } failedDraft)
        {
            var errorMessage = sendOutcome switch
            {
                ChatSendOutcome.Deferred => LocalizationHelper.GetString("Chat_Error_SendDeferred"),
                ChatSendOutcome.Indeterminate => LocalizationHelper.GetString("Chat_Error_SendOutcomeUnknown"),
                _ => LocalizationHelper.GetString("Chat_Notification_SendFailed")
            };
            _placement?.ReportDraftSendStatus(failedDraft.Key, errorMessage);
        }
        if (draft?.GatewaySessionKey is { Length: > 0 } materializedSessionKey)
        {
            if (accepted)
            {
                draft.MarkCompleted();
                _drafts.Remove(draft.Key);
                if (StillLive())
                    NotifyDraftPromoted(draft);
            }
            if (accepted && StillLive() && sendSelectionRevision == _selectionRevision)
                TrySelectSession(materializedSessionKey);
        }
        return !_disposed && accepted;
    }

    private void RecordDraftMaterialized(ChatDraft draft)
    {
        if (draft.GatewaySessionKey is not { Length: > 0 } sessionKey)
            return;
        _vm.BindMaterializedDraft(draft.Key, sessionKey);
        _placement?.MarkCreatedSession(sessionKey);
    }

    private void NotifyDraftPromoted(ChatDraft draft)
    {
        if (draft.GatewaySessionKey is not { Length: > 0 } sessionKey)
            return;
        _vm.PromoteMaterializedDraft(draft.Key, sessionKey);
        _placement?.MarkCreatedSession(sessionKey);
        _hostActions.SessionCreated?.Invoke(sessionKey);
        _hostActions.SessionPromoted?.Invoke(draft.Key, sessionKey);
    }

    public void Stop()
    {
        if (_disposed)
            return;
        if (_vm.Inputs?.CurrentThread.Id is not { } threadId)
            return;

        FireAndForget(_ => _port.StopResponseAsync(threadId, _lifetimeToken));
    }

    public void CancelQueuedMessage(string queuedMessageId)
    {
        if (_disposed)
            return;
        if (_vm.Inputs?.CurrentThread.Id is not { } threadId)
            return;

        FireAndForget(_ => _port.CancelQueuedMessageAsync(threadId, queuedMessageId, _lifetimeToken));
    }

    public void SetModel(string model)
    {
        if (!TryGetSessionOptionThread(out var threadId))
            return;

        if (FindDraft(threadId) is { } draft)
        {
            draft.SetModel(model, _vm.ModelChoices?.FirstOrDefault(choice => choice.SelectionId == model));
            DraftChanged?.Invoke();
        }
        else FireAndForget(_ => _port.SetModelAsync(threadId, model, _lifetimeToken));
    }

    public void ClearModel()
    {
        if (!TryGetSessionOptionThread(out var threadId))
            return;

        if (FindDraft(threadId) is { } draft)
        {
            draft.SetModel(null);
            DraftChanged?.Invoke();
        }
        else FireAndForget(_ => _port.ClearModelAsync(threadId, _lifetimeToken));
    }

    public void SetThinkingLevel(string level)
    {
        if (!TryGetSessionOptionThread(out var threadId))
            return;
        if (_vm.ThinkingProfile?.Levels?.Any(option => option.Id == level) != true)
        {
            System.Diagnostics.Trace.WriteLine("[chat] Thinking change ignored because the current profile does not advertise that choice.");
            return;
        }

        if (FindDraft(threadId) is { } draft)
        {
            draft.SetThinkingLevel(level);
            DraftChanged?.Invoke();
        }
        else FireAndForget(_ => _port.SetThinkingLevelAsync(threadId, level, _lifetimeToken));
    }

    public void ClearThinkingLevel()
    {
        if (!TryGetSessionOptionThread(out var threadId))
            return;

        if (FindDraft(threadId) is { } draft)
        {
            draft.SetThinkingLevel(null);
            DraftChanged?.Invoke();
        }
        else FireAndForget(_ => _port.ClearThinkingLevelAsync(threadId, _lifetimeToken));
    }

    private bool TryGetSessionOptionThread(out string threadId)
    {
        threadId = string.Empty;
        if (_disposed || _vm.Inputs is not { } inputs)
            return false;
        if (!inputs.CanChangeSessionOptions || IsSendInProgress)
        {
            System.Diagnostics.Trace.WriteLine("[chat] Session option change ignored while disconnected, sending, or message options are disabled.");
            return false;
        }
        threadId = inputs.CurrentThread.Id;
        return true;
    }

    internal Task ReconcileModelCatalogAsync(ChatComposerInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var sessionKey = inputs.ConnectionState == "connected"
            && inputs.SessionModelCatalogEligible
            && _port.SupportsSessionScopedModelCatalog
                ? inputs.CurrentThread.Id
                : null;
        var requestKey = new ModelCatalogRequestKey(
            sessionKey,
            inputs.CurrentThread.Model,
            inputs.CurrentThread.ModelProvider,
            inputs.CurrentThread.AgentId,
            _port.ModelCatalogRevision);

        int operation;
        int generation;
        lock (_operationGate)
        {
            if (_disposed || _modelCatalogRequestKey == requestKey)
                return Task.CompletedTask;

            _modelCatalogRequestKey = requestKey;
            operation = ++_modelCatalogOperation;
            generation = _generation;
            if (sessionKey is null)
            {
                _vm.SetSessionModelCatalog(null);
                return Task.CompletedTask;
            }

            _vm.SetSessionModelCatalog(new ChatSessionModelCatalog(
                sessionKey,
                ChatModelCatalogStatus.Loading,
                []));
        }

        return LoadSessionModelCatalogAsync(sessionKey, requestKey, operation, generation);
    }

    private async Task LoadSessionModelCatalogAsync(
        string sessionKey,
        ModelCatalogRequestKey requestKey,
        int operation,
        int generation)
    {
        ModelsListInfo? models = null;
        Exception? failure = null;
        for (var attempt = 0; attempt < 2 && models is null; attempt++)
        {
            try
            {
                models = await _port.RequestSessionModelsListAsync(
                    sessionKey,
                    _lifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        if (models is null)
            System.Diagnostics.Trace.WriteLine($"[chat] session models.list failed: {failure}");
        var catalog = new ChatSessionModelCatalog(
            sessionKey,
            models is null ? ChatModelCatalogStatus.Unavailable : ChatModelCatalogStatus.Ready,
            ChatModelChoice.FromModelsList(models));

        lock (_operationGate)
        {
            if (_disposed
                || generation != _generation
                || operation != _modelCatalogOperation
                || _modelCatalogRequestKey != requestKey)
            {
                return;
            }
            _vm.SetSessionModelCatalog(catalog);
        }
    }

    /// <summary>Requests a command-catalog refresh using the shared lifetime token
    /// so the outstanding request is actually
    /// canceled on dispose. Refreshed results flow back only through the root's
    /// provider-subscribed snapshot/<c>ApplyInputs</c> path (already monotonic-guarded),
    /// so this call itself owns no VM mutation to fence beyond disposal/cancellation.</summary>
    public void RequestCommandCatalog()
    {
        if (_disposed)
            return;

        FireAndForget(_ => _port.EnsureCommandCatalogAsync(_lifetimeToken));
    }

    /// <summary>Ingests attachments that originate outside the declarative tree (the
    /// host file picker). Bound once at session creation, not reassigned per render.
    /// No-ops after disposal.</summary>
    public void AddAttachments(IReadOnlyList<ChatAttachment> attachments)
    {
        if (_disposed)
            return;

        _vm.AddAttachments(attachments);
    }

    internal Action<IReadOnlyList<ChatAttachment>> CreateAttachmentAppender()
    {
        if (_disposed)
            return static _ => { };

        var append = _vm.CreateAttachmentAppender();
        return attachments =>
        {
            if (!_disposed)
                append(attachments);
        };
    }

    public void RemoveAttachment(ChatAttachment attachment)
    {
        if (_disposed)
            return;

        _vm.RemoveAttachment(attachment);
    }

    public void ToggleSpeakerMuted()
    {
        if (_disposed)
            return;

        var next = !_vm.IsSpeakerMuted;
        _vm.SetSpeakerMuted(next);
        _hostActions.SpeakerMuteChanged?.Invoke(next);
    }

    /// <summary>Starts a voice-capture operation. Cancels any prior in-flight capture,
    /// assigns a new monotonic operation ID, and fences the eventual completion so a
    /// stale capture (superseded, unmounted, or disposed) cannot mutate the view model.
    /// No-ops after disposal.</summary>
    public void StartVoiceRecording()
    {
        if (_disposed || _hostActions.VoiceCaptureRequest is not { } request || _vm.IsRecording)
            return;

#if OPENCLAW_TRAY_TESTS
        TestOnlyBeforeVoiceRegistration?.Invoke();
#endif

        CancellationTokenSource cancellation;
        CancellationTokenSource? superseded;
        Task<string?> requestTask;
        int operation;
        int generationAtStart;
        Action<string> appendTranscript;

        lock (_operationGate)
        {
            if (_disposed || !_composerVisible || _vm.IsRecording)
                return;

            cancellation = new CancellationTokenSource();
            superseded = _voiceCancellation;
            _voiceCancellation = cancellation;
            operation = ++_voiceOperation;
            _voiceStopOperation = 0;
            generationAtStart = _generation;
            appendTranscript = _vm.CreateVoiceTranscriptAppender();
            _vm.SetRecording(true);

            try
            {
                requestTask = request(
                    cancellation.Token,
                    () => SetVoiceRecordingStartedIfCurrent(cancellation, operation, generationAtStart))
                    ?? Task.FromException<string?>(new InvalidOperationException("Voice capture returned no task."));
            }
            catch (Exception ex)
            {
                requestTask = Task.FromException<string?>(ex);
            }
        }

        // The external request is synchronously initiated while registration is
        // linearized above; all awaiting and cancellation happen after releasing
        // the operation gate.
        TryCancel(superseded);
        _ = ReceiveVoiceAsync(requestTask, cancellation, operation, generationAtStart, appendTranscript);
    }

    /// <summary>Requests cancellation of the in-flight voice capture. The capture's
    /// own completion path decides whether a partial transcript survives. No-ops
    /// after disposal (Dispose already cancels any in-flight capture).</summary>
    public void StopVoiceRecording()
    {
        if (_disposed)
            return;

        CancellationTokenSource? cancellation;
        lock (_operationGate)
        {
            if (_disposed)
                return;

            _voiceStopOperation = _voiceOperation;
            cancellation = _voiceCancellation;
        }

        TryCancel(cancellation);
    }

    /// <summary>Suspends hidden-host capture without accepting a late transcript
    /// or discarding the composer's existing draft and attachments.</summary>
    internal void CancelVoiceRecording()
    {
        CancellationTokenSource? cancellation;
        lock (_operationGate)
        {
            if (_disposed)
                return;
            cancellation = InvalidateVoiceRecordingLocked();
        }
        TryCancel(cancellation);
    }

    internal void SetComposerVisible(bool visible)
    {
        CancellationTokenSource? cancellation = null;
        lock (_operationGate)
        {
            if (_disposed || _composerVisible == visible)
                return;
            _composerVisible = visible;
            if (!visible)
                cancellation = InvalidateVoiceRecordingLocked();
        }
        TryCancel(cancellation);
    }

    private CancellationTokenSource? InvalidateVoiceRecordingLocked()
    {
        var cancellation = _voiceCancellation;
        _voiceCancellation = null;
        _voiceOperation++;
        _voiceStopOperation = 0;
        _vm.SetRecording(false);
        return cancellation;
    }

    private void SetVoiceRecordingStartedIfCurrent(
        CancellationTokenSource cancellation,
        int operation,
        int generationAtStart)
    {
        lock (_operationGate)
        {
            if (!_disposed
                && generationAtStart == _generation
                && operation == _voiceOperation
                && ReferenceEquals(_voiceCancellation, cancellation))
            {
                _vm.SetRecording(true);
            }
        }
    }

    private async Task ReceiveVoiceAsync(
        Task<string?> requestTask,
        CancellationTokenSource cancellation,
        int operation,
        int generationAtStart,
        Action<string> appendTranscript)
    {
        try
        {
            var transcript = await requestTask.ConfigureAwait(true);
            lock (_operationGate)
            {
                var stoppedByUser = _voiceStopOperation == operation;
                if (!_disposed
                    && generationAtStart == _generation
                    && operation == _voiceOperation
                    && ReferenceEquals(_voiceCancellation, cancellation)
                    && (!cancellation.IsCancellationRequested || stoppedByUser)
                    && !string.IsNullOrWhiteSpace(transcript))
                {
                    appendTranscript(transcript);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            OpenClawTray.Services.Logger.Debug($"Reactor chat composer voice request failed: {ex.Message}");
        }
        finally
        {
            lock (_operationGate)
            {
                if (ReferenceEquals(_voiceCancellation, cancellation))
                    _voiceCancellation = null;
                if (!_disposed
                    && generationAtStart == _generation
                    && _voiceOperation == operation)
                {
                    _vm.SetRecording(false);
                }
            }

            cancellation.Dispose();
#if OPENCLAW_TRAY_TESTS
            TestOnlyVoiceOperationCleanedUp?.Invoke();
#endif
        }
    }

    private static void TryCancel(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The operation completion owns disposal and may win this race.
        }
    }

    /// <summary>Invokes <paramref name="operation"/> synchronously (on the caller's
    /// thread) to obtain its Task, then observes completion/errors without awaiting.
    /// Invoking synchronously — rather than deferring the call itself into
    /// <c>Task.Run</c> — preserves call order when the UI issues several of these in
    /// quick succession (for example two rapid model picks), matching the pre-D2
    /// root's <c>ObserveFireAndForget(props.Provider.SetModelAsync(...))</c> pattern
    /// where the provider call itself was already evaluated eagerly at the call site.</summary>
    private void FireAndForget(Func<CancellationToken, Task> operation)
    {
#if OPENCLAW_TRAY_TESTS
        TestOnlyBeforeFireAndForgetSynchronousInvocation?.Invoke();
#endif

        Task task;
        try
        {
            task = operation(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[chat] operation failed: {ex}");
            return;
        }

        _ = ObserveAsync(task);

        static async Task ObserveAsync(Task pending)
        {
            try { await pending.ConfigureAwait(true); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"[chat] operation failed: {ex}"); }
        }
    }

    /// <summary>Marks the controller disposed, cancels every outstanding operation
    /// (voice, paste, and the shared lifetime token used by stop/queue-cancel/model/
    /// thinking/catalog/send), and bumps the generation so any already-running
    /// completion is fenced out. Idempotent: repeated calls are a no-op.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        CancellationTokenSource? voiceCancellation;
        CancellationTokenSource? pasteCancellation;
        lock (_operationGate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _generation++;
            voiceCancellation = _voiceCancellation;
            _voiceCancellation = null;
            pasteCancellation = _pasteCancellation;
            _pasteCancellation = null;
        }

        // Cancellation invokes registered callbacks synchronously. Run it only
        // after releasing the registration gate so callbacks may safely re-enter
        // the controller or wait for operation cleanup. The winning Dispose call
        // still returns only after every cancellation request has been issued.
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        TryCancel(voiceCancellation);
        TryCancel(pasteCancellation);
    }
}
