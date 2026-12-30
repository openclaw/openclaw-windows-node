using OpenClaw.Shared;
using OpenClaw.Shared.Dashboards;
using OpenClawTray.Services;
using System.Text.Json;

namespace OpenClawTray.Chat;

/// <summary>
/// Subset of <see cref="OpenClawGatewayClient"/> needed by
/// <see cref="OpenClawChatDataProvider"/>. Exposed as an interface so the
/// provider can be unit-tested without a live WebSocket connection.
/// </summary>
public interface IChatGatewayBridge : IDisposable
{
    bool IsConnected { get; }
    IOperatorGatewayClient? OperatorClient => null;
    IBoardGatewayClient? BoardClient => null;
    string? AuthenticatedProfileId => null;
    bool IsLinkReaderMethodAdvertised(string method) => false;
    IReadOnlyList<ControlUiLinkReaderDescriptor> AdvertisedControlUiLinkReaders =>
        Array.Empty<ControlUiLinkReaderDescriptor>();
    long? LinkReaderConnectionEpoch => null;
    Task<JsonElement> RequestLinkReaderAsync(
        string method, object parameters, long expectedConnectionEpoch, CancellationToken cancellationToken) =>
        Task.FromException<JsonElement>(new NotSupportedException("Link readers are unavailable on this chat bridge."));
    Task<JsonElement> RequestPageLinkPreviewAsync(
        Uri uri, long expectedConnectionEpoch, CancellationToken cancellationToken) =>
        Task.FromException<JsonElement>(new NotSupportedException("Page link previews are unavailable on this chat bridge."));
    ChatToolDetailsProfileState ToolDetailsProfileState => default;
    string? LinkBrowserProfileId => null;
    string? GatewayRecordId => null;
    bool ToolDetailsAvailable => ToolDetailsProfileState.IsAvailable;
    event EventHandler? ToolDetailsInvalidated { add { } remove { } }
    ConnectionStatus CurrentStatus { get; }
    /// <summary>Canonical main session key resolved by the gateway handshake; <c>null</c> until ready.</summary>
    string? MainSessionKey { get; }
    /// <summary><see cref="MainSessionKey"/> with a legacy alias expanded under the advertised default agent.</summary>
    string? CanonicalMainSessionKey => MainSessionKey;
    /// <summary>The default agent, which the shared model list describes; null when unknown or not a real default.</summary>
    string? DefaultAgentId => null;
    /// <summary>True once the gateway handshake has resolved session defaults.</summary>
    bool HasHandshakeSnapshot { get; }
    IChatPlacementGateway? PlacementGateway => null;
    SessionInfo[] GetSessionList();
    ModelsListInfo? GetCurrentModelsList();
    bool SupportsSessionScopedModelCatalog => false;
    Task<ModelsListInfo?> RequestSessionModelsListAsync(string sessionKey) =>
        Task.FromResult<ModelsListInfo?>(null);

    /// <summary>
    /// If the underlying gateway client was already Connected by the time
    /// the bridge was constructed (so the bridge missed the
    /// <see cref="StatusChanged"/> → Connected edge), proactively re-request
    /// the models list and sessions snapshot so the chat composer's
    /// dropdowns populate without waiting for the user to send a message.
    ///
    /// Callers should invoke this AFTER subscribing to
    /// <see cref="ModelsListUpdated"/> and <see cref="SessionsUpdated"/> so
    /// they actually receive the resulting frames — firing the request
    /// before subscription leaves the response handler unset and the
    /// dropdowns stale until the next gateway-driven update.
    /// </summary>
    void StartProactiveBootstrap();

    Task SendChatMessageAsync(string message, string? sessionKey, string? sessionId, IReadOnlyList<ChatAttachment>? attachments = null);
    Task<ChatSendResult> SendChatMessageForRunAsync(
        string message,
        string? sessionKey,
        string? sessionId,
        IReadOnlyList<ChatAttachment>? attachments = null,
        string? idempotencyKey = null);
    /// <summary>
    /// Fetches the gateway command catalog (<c>commands.list</c>) via the typed
    /// protocol API. Returns a <see cref="CommandCatalog"/> whose
    /// <see cref="CommandCatalog.IsSupported"/> is <c>false</c> when the gateway
    /// does not implement the method. Request/response — no event subscription.
    /// </summary>
    Task<CommandCatalog> ListCommandsAsync(CommandCatalogQuery? query = null);
    Task<SessionCreateResult> CreateSessionAsync(SessionCreateRequest request) =>
        Task.FromResult(new SessionCreateResult
        {
            Ok = false,
            IsSupported = false,
            Error = "sessions.create is not supported by this chat bridge."
        });
    Task<bool> ResetSessionAsync(string sessionKey) => Task.FromResult(false);
    Task<SessionResetResult> ResetSessionDetailedAsync(string sessionKey) =>
        Task.FromResult(new SessionResetResult
        {
            Ok = false,
            Error = "Response-aware sessions.reset is not supported by this chat bridge."
        });
    Task<bool> CompactSessionAsync(string sessionKey, int maxLines = 400) => Task.FromResult(false);
    Task<SessionCompactResult> CompactSessionDetailedAsync(string sessionKey) =>
        Task.FromResult(new SessionCompactResult
        {
            Ok = false,
            Error = "Response-aware sessions.compact is not supported by this chat bridge."
        });
    Task RequestSessionsAsync() => Task.CompletedTask;
    Task<JsonElement> RequestAgentIdentityAsync(string agentId) =>
        Task.FromException<JsonElement>(new NotSupportedException("Agent identity is unavailable."));
    Task PatchSessionModelAsync(string sessionKey, string model);
    /// <summary>
    /// Clears the session's model override (tri-state <c>sessions.patch</c> with
    /// an explicit JSON null), reverting the session to the gateway/agent
    /// default. Distinct from <see cref="PatchSessionModelAsync"/>, which sets a
    /// concrete model.
    /// </summary>
    Task ClearSessionModelAsync(string sessionKey);
    Task PatchSessionThinkingLevelAsync(string sessionKey, string thinkingLevel);
    /// <summary>
    /// Clears the session's thinking-level override with an explicit JSON null,
    /// restoring the gateway/provider default.
    /// </summary>
    Task ClearSessionThinkingLevelAsync(string sessionKey);
    Task<ChatHistoryInfo> RequestChatHistoryAsync(string? sessionKey);
    Task<ChatHistoryTerminalRun?> RequestChatHistoryQueueConfirmationAsync(string sessionKey, string sessionId,
        long connectionEpoch, CancellationToken cancellationToken) => Task.FromResult<ChatHistoryTerminalRun?>(null);
    Task<ChatHistoryInfo> RequestOlderChatHistoryAsync(string sessionKey, ChatHistoryPageRequest page) =>
        Task.FromException<ChatHistoryInfo>(new NotSupportedException("Older history is not available on this bridge."));
    long? ChatMessageReadConnectionEpoch => null;
    object GatewayAuthorityIdentity => this;
    bool IsAgentsListUnsupported => false;
    Task PatchSessionConfirmedAsync(string sessionKey, SessionPatch patch, long connectionEpoch) =>
        Task.FromException(new NotSupportedException("Response-confirmed session patches are unavailable on this bridge."));
    /// <summary>Reads the session's file list through <c>sessions.files.list</c>; unsupported when the bridge has no Gateway.</summary>
    Task<SessionFileList> ListSessionFilesAsync(string sessionKey) =>
        Task.FromResult(new SessionFileList { Key = sessionKey, IsSupported = false });
    Task<ChatMessageReadResult> RequestChatMessageAsync(
        string sessionKey, string sessionId, string messageId, int maxChars,
        long expectedConnectionEpoch, CancellationToken cancellationToken) =>
        Task.FromResult(new ChatMessageReadResult(ChatMessageReadStatus.Unsupported));
    Task<AssistantMediaResolutionResult> ResolveAssistantMediaAsync(
        string sessionKey,
        ChatMediaContentInfo media,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AssistantMediaResolutionResult.Unavailable);
    /// <summary>
    /// Reads one session workspace file (<c>sessions.files.get</c>) on the given connection epoch. The client
    /// bounds the whole call, including queueing and sending, and honors cancellation; there is no retry.
    /// </summary>
    Task<SessionFileContent> GetSessionFileAsync(
        string sessionKey, string path, long expectedConnectionEpoch, CancellationToken cancellationToken) =>
        Task.FromResult(new SessionFileContent { Key = sessionKey, Path = path, IsSupported = false });
    /// <summary>
    /// Downloads a structured file attachment through the default browser. The bridge
    /// resolves the ticketed Gateway URL and launches it itself; callers only receive the
    /// typed outcome, never the URL or ticket.
    /// </summary>
    Task<AssistantFileDownloadStatus> DownloadAssistantFileAsync(
        string sessionKey,
        ChatMediaContentInfo media,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AssistantFileDownloadStatus.Unavailable);
    /// <summary>True when the current connection advertises <c>skills.workshop.undo</c> with <c>operator.admin</c>.</summary>
    bool CanUndoSkillChanges => false;
    /// <summary>
    /// Reverts one learned-skill notice's review as a unit. A timeout, disconnect or Gateway error reports
    /// <see cref="ChatSkillUndoOutcome.Failed"/>; the Gateway's idempotent Undo makes a manual retry safe.
    /// </summary>
    Task<ChatSkillUndoOutcome> UndoSkillChangesAsync(ChatSkillChangeNotice notice, CancellationToken cancellationToken) =>
        Task.FromResult(ChatSkillUndoOutcome.Unavailable);
    Task SendChatAbortAsync(string runId, string? sessionKey = null);
    Task ResolveExecApprovalAsync(string approvalId, string decision);

    event EventHandler<ConnectionStatus>? StatusChanged;
    event EventHandler<SessionInfo[]>? SessionsUpdated;
    event EventHandler<SessionUsageSnapshot>? SessionUsageSnapshotUpdated;
    event EventHandler<SessionListChange>? SessionListChanged { add { } remove { } }
    event EventHandler<SessionCommandResult>? SessionCommandCompleted;
    event EventHandler<ChatMessageInfo>? ChatMessageReceived;
    event EventHandler<AgentEventInfo>? AgentEventReceived;
    event EventHandler<ModelsListInfo>? ModelsListUpdated;
    event EventHandler? ModelCatalogInvalidated
    {
        add { }
        remove { }
    }
    event EventHandler? PluginCapabilitiesUpdated
    {
        add { }
        remove { }
    }
}

/// <summary>
/// Production bridge wrapping a real <see cref="OpenClawGatewayClient"/>.
/// </summary>
public sealed class GatewayClientChatBridge : IChatGatewayBridge, IChatQuestionGateway, IChatTaskSuggestionGateway
{
    private readonly OpenClawGatewayClient _client;
    private readonly EventHandler<ConnectionStatus> _statusChangedHandler;
    private readonly EventHandler<SessionInfo[]> _sessionsUpdatedHandler;
    private readonly EventHandler<SessionUsageSnapshot> _sessionUsageSnapshotUpdatedHandler;
    private readonly EventHandler<SessionListChange> _sessionListChangedHandler;
    private readonly EventHandler<SessionCommandResult> _sessionCommandCompletedHandler;
    private readonly EventHandler<ChatMessageInfo> _chatMessageReceivedHandler;
    private readonly EventHandler<AgentEventInfo> _agentEventReceivedHandler;
    private readonly EventHandler<ModelsListInfo> _modelsListUpdatedHandler;
    private readonly EventHandler _modelCatalogInvalidatedHandler;
    private readonly EventHandler _pluginCapabilitiesUpdatedHandler;
    private readonly EventHandler _toolDetailsInvalidatedHandler;
    private readonly ChatToolDetailsProfile _toolDetailsProfile;
    // _currentStatus is written from the gateway client's StatusChanged
    // callback (arbitrary thread) and read from CurrentStatus on the UI
    // thread. ``volatile`` gives us a memory barrier so the reader can't
    // observe a torn or stale value after the writer fires. Atomicity for
    // ConnectionStatus (4-byte enum) is guaranteed by the CLR.
    //
    // Seeded from the client's current state *before* the StatusChanged
    // handler is subscribed (see ctor) so a real StatusChanged edge that
    // fires during construction can't be stomped back by a stale seed.
    private volatile ConnectionStatus _currentStatus = ConnectionStatus.Disconnected;
    private ModelsListInfo? _currentModels;
    private readonly Func<Uri, Task<bool>> _launchUri;
    private bool _disposed;

    public GatewayClientChatBridge(
        OpenClawGatewayClient client,
        Func<Uri, Task<bool>>? launchUri = null,
        string? gatewayRecordId = null)
    {
        _client = client;
        GatewayRecordId = gatewayRecordId;
        _toolDetailsProfile = new ChatToolDetailsProfile(client,
            () => ToolDetailsInvalidated?.Invoke(this, EventArgs.Empty),
            category => Logger.Warn($"[ChatBridge] tool details profile unavailable ({category})."));
        PlacementGateway = client.CreateChatPlacementGateway();
        _launchUri = launchUri ?? LaunchWithDefaultBrowserAsync;
        _statusChangedHandler = (s, e) =>
        {
            _currentStatus = e;
            if (e != ConnectionStatus.Connected)
                _currentModels = null;
            StatusChanged?.Invoke(s, e);
            RefreshToolDetailsProfile();
            // Fetch the available models list whenever we connect so the
            // chat composer dropdown is populated without needing to open
            // the Hub's SessionsPage first.
            if (e == ConnectionStatus.Connected)
            {
                Logger.Info("[ChatBridge] StatusChanged→Connected: requesting models.list");
                _ = _client.RequestModelsListAsync();
            }
        };
        _sessionsUpdatedHandler = (s, e) => SessionsUpdated?.Invoke(s, e);
        _sessionUsageSnapshotUpdatedHandler = (s, e) =>
            SessionUsageSnapshotUpdated?.Invoke(s, e);
        _sessionListChangedHandler = (s, e) => SessionListChanged?.Invoke(s, e);
        _sessionCommandCompletedHandler = (s, e) => SessionCommandCompleted?.Invoke(s, e);
        _chatMessageReceivedHandler = (s, e) => ChatMessageReceived?.Invoke(s, e);
        _agentEventReceivedHandler = (s, e) => AgentEventReceived?.Invoke(s, e);
        _modelsListUpdatedHandler = (s, e) =>
        {
            _currentModels = e;
            ModelsListUpdated?.Invoke(s, e);
        };
        _modelCatalogInvalidatedHandler = (s, e) => ModelCatalogInvalidated?.Invoke(s, e);
        _pluginCapabilitiesUpdatedHandler = (s, e) => PluginCapabilitiesUpdated?.Invoke(s, e);
        _toolDetailsInvalidatedHandler = (_, _) =>
        {
            TaskOperatorIdentityInvalidated?.Invoke(this, EventArgs.Empty);
            RefreshToolDetailsProfile(profileInvalidated: true);
        };

        // Subscribe StatusChanged BEFORE reading the seed so any
        // ``StatusChanged → X`` edge that fires during construction is
        // captured by our handler. We then read the live property and
        // reconcile ``_currentStatus`` so callers that hit
        // ``CurrentStatus`` immediately (before any further edge) see
        // truth rather than the default ``Disconnected``.
        //
        // The seed only writes if ``_currentStatus`` is still
        // ``Disconnected`` (its default). If a handler edge fired in
        // the subscribe→read window — including intermediate states
        // like ``Connecting`` — the handler's write is preserved
        // rather than collapsed by the 2-state read of
        // ``IsConnectedToGateway``. ``volatile`` covers atomic reads.
        _client.StatusChanged += _statusChangedHandler;
        _client.SessionsUpdated += _sessionsUpdatedHandler;
        _client.SessionUsageSnapshotUpdated += _sessionUsageSnapshotUpdatedHandler;
        _client.SessionListChanged += _sessionListChangedHandler;
        _client.SessionCommandCompleted += _sessionCommandCompletedHandler;
        _client.ChatMessageReceived += _chatMessageReceivedHandler;
        _client.AgentEventReceived += _agentEventReceivedHandler;
        _client.ModelsListUpdated += _modelsListUpdatedHandler;
        _client.ModelCatalogInvalidated += _modelCatalogInvalidatedHandler;
        _client.PluginCapabilitiesUpdated += _pluginCapabilitiesUpdatedHandler;
        _client.SelfProfileChanged += _toolDetailsInvalidatedHandler;

        if (_currentStatus == ConnectionStatus.Disconnected)
        {
            _currentStatus = _client.IsConnectedToGateway
                ? ConnectionStatus.Connected
                : ConnectionStatus.Disconnected;
        }

        Logger.Info($"[ChatBridge] ctor: IsConnectedToGateway={_client.IsConnectedToGateway}");
        // The actual proactive models.list/sessions.list request is
        // deferred to StartProactiveBootstrap() — kicking it off here
        // would race the provider's subscription to ModelsListUpdated:
        // the response can arrive before the provider has wired its
        // handler, leaving the composer dropdowns empty until the next
        // gateway-driven update.
    }

    public void StartProactiveBootstrap()
    {
        if (_disposed) return;
        if (!_client.IsConnectedToGateway) return;
        RefreshToolDetailsProfile();
        Logger.Info("[ChatBridge] proactive: requesting models.list and sessions.list");
        try { _ = _client.RequestModelsListAsync(); } catch (Exception ex) { Logger.Warn($"[ChatBridge] proactive models.list failed: {ex.Message}"); }
        try { _ = _client.RequestSessionsAsync(); } catch (Exception ex) { Logger.Warn($"[ChatBridge] proactive sessions.list failed: {ex.Message}"); }
    }

    public bool IsConnected => _client.IsConnectedToGateway;
    public IOperatorGatewayClient OperatorClient => _client;
    public IBoardGatewayClient BoardClient => _client;
    public string? AuthenticatedProfileId => _toolDetailsProfile.ProfileId;
    public bool IsLinkReaderMethodAdvertised(string method) =>
        !string.IsNullOrWhiteSpace(method) &&
        CanReadLinkMetadata() &&
        _client.AdvertisedServerMethods.Contains(method, StringComparer.Ordinal);
    public IReadOnlyList<ControlUiLinkReaderDescriptor> AdvertisedControlUiLinkReaders =>
        CanReadLinkMetadata()
            ? _client.AdvertisedControlUiLinkReaders
                .Where(reader => _client.AdvertisedServerMethods.Contains(reader.DetailMethod, StringComparer.Ordinal))
                .ToArray()
            : Array.Empty<ControlUiLinkReaderDescriptor>();
    public long? LinkReaderConnectionEpoch => _client.SessionMutationConnectionEpoch;

    public Task<JsonElement> RequestLinkReaderAsync(
        string method, object parameters, long expectedConnectionEpoch, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(method) || method.Length > 128 ||
            !_client.AdvertisedServerMethods.Contains(method, StringComparer.Ordinal) ||
            !ChatLinkReaderPolicy.IsReaderMethod(method, AdvertisedControlUiLinkReaders))
            throw new NotSupportedException("The Gateway does not advertise this link-reader method.");
        EnsureLinkReaderReadAccess(expectedConnectionEpoch);
        var request = _client.SendLinkReaderRequestOnConnectionAsync(
            method, parameters, expectedConnectionEpoch, 12000, cancellationToken);
        return AwaitLinkReadAsync(request, cancellationToken);
    }

    public Task<JsonElement> RequestPageLinkPreviewAsync(
        Uri uri, long expectedConnectionEpoch, CancellationToken cancellationToken)
    {
        if (!ChatLinkReaderPolicy.IsPagePreviewUriAllowed(uri))
            throw new ArgumentException("Only bounded public HTTP and HTTPS URLs can be previewed.", nameof(uri));
        if (!IsLinkReaderMethodAdvertised("controlUi.linkPreview"))
            throw new NotSupportedException("The Gateway does not advertise page previews.");
        EnsureLinkReaderReadAccess(expectedConnectionEpoch);
        var request = _client.SendLinkReaderRequestOnConnectionAsync(
            "controlUi.linkPreview", new { url = uri.AbsoluteUri }, expectedConnectionEpoch, 8000, cancellationToken);
        return AwaitLinkReadAsync(request, cancellationToken);
    }

    private void EnsureLinkReaderReadAccess(long expectedConnectionEpoch)
    {
        if (!CanReadLinkMetadata() ||
            _client.SessionMutationConnectionEpoch != expectedConnectionEpoch)
            throw new UnauthorizedAccessException("The current Gateway connection is not authorized to read link previews.");
    }

    private bool CanReadLinkMetadata() =>
        ChatLinkReaderPolicy.HasReadScope(_client.GrantedOperatorScopes);

    private static async Task<JsonElement> AwaitLinkReadAsync(Task<JsonElement> request, CancellationToken cancellationToken)
    {
        try
        {
            return await request.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = request.ContinueWith(
                completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }
    public ChatToolDetailsProfileState ToolDetailsProfileState => _toolDetailsProfile.Snapshot;
    public string? LinkBrowserProfileId => _toolDetailsProfile.BrowserProfileId;
    public string? GatewayRecordId { get; }
    public bool ToolDetailsAvailable => ToolDetailsProfileState.IsAvailable;
    public event EventHandler? ToolDetailsInvalidated;
    private void RefreshToolDetailsProfile(bool profileInvalidated = false)
    {
        _ = _toolDetailsProfile.RefreshAsync(profileInvalidated).ContinueWith(task =>
            Logger.Warn($"[ChatBridge] tool details profile refresh failed ({task.Exception!.GetBaseException().GetType().Name})."),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }
    public IChatPlacementGateway PlacementGateway { get; }
    public event EventHandler<GatewayQuestionEvent>? QuestionReceived
    {
        add => _client.QuestionReceived += value;
        remove => _client.QuestionReceived -= value;
    }
    public event EventHandler? QuestionProtocolError
    {
        add => _client.QuestionProtocolError += value;
        remove => _client.QuestionProtocolError -= value;
    }
    public event EventHandler? TaskOperatorIdentityInvalidated;
    public long? TaskConnectionEpoch => _client.SessionMutationConnectionEpoch;
    public bool TaskSuggestionsSupported => _client.SupportsTaskSuggestions;
    public bool TaskCloudSupported => _client.SupportsTaskSuggestionCloud;
    public bool TaskAcceptanceSupported => _client.CanAcceptTaskSuggestions && _client.SupportsTaskSuggestionModes;
    public bool TaskAdministratorRequired => _client.TaskSuggestionAdministratorRequired;
    public async Task<string?> ReadTaskOperatorIdentityAsync(long epoch)
    {
        var device = _client.AuthenticatedSigningDeviceId;
        if (device is null || !_client.SupportsTaskSuggestions) return null;
        var response = await _client.ReadTaskSuggestionOperatorProfileAsync(epoch,
            WorkspaceIdentitySource.UserSelfTimeoutMs()).ConfigureAwait(false);
        var profile = WorkspaceIdentitySource.ReadProfile(response).ProfileId;
        if (_client.SessionMutationConnectionEpoch != epoch || _client.AuthenticatedSigningDeviceId != device) return null;
        return System.Text.Json.JsonSerializer.Serialize(new[] { device, profile });
    }
    public bool TaskDismissalSupported => _client.CanDismissTaskSuggestions;
    public event EventHandler? TaskSuggestionsInvalidated
    {
        add => _client.TaskSuggestionsInvalidated += value;
        remove => _client.TaskSuggestionsInvalidated -= value;
    }
    public Task<GatewayTaskSuggestionList> ListTaskSuggestionsAsync(long epoch) => _client.ListTaskSuggestionsAsync(epoch);
    public Task<string> AcceptTaskSuggestionAsync(GatewayTaskAcceptance request, long epoch) => _client.AcceptTaskSuggestionAsync(request, epoch);
    public Task<bool> DismissTaskSuggestionAsync(string id, long epoch) => _client.DismissTaskSuggestionAsync(id, epoch);
    public Task<GatewayQuestionList> ListQuestionsAsync() => _client.ListQuestionsAsync();
    public Task<GatewayQuestionRequest> GetQuestionAsync(string id) => _client.GetQuestionAsync(id);
    public Task<string> ResolveQuestionAsync(string id, IReadOnlyDictionary<string, string[]>? answers) =>
        _client.ResolveQuestionAsync(id, answers);
    public ConnectionStatus CurrentStatus => _currentStatus;
    public string? MainSessionKey => _client.MainSessionKey;
    public string? CanonicalMainSessionKey => _client.CanonicalMainSessionKey;
    public string? DefaultAgentId =>
        _client.SessionDefaults is { SelectionRequired: false } defaults ? defaults.DefaultAgentId : null;
    public bool HasHandshakeSnapshot => _client.HasHandshakeSnapshot;
    public SessionInfo[] GetSessionList() => _client.GetSessionList();
    public ModelsListInfo? GetCurrentModelsList() => _currentModels;
    public bool SupportsSessionScopedModelCatalog =>
        _client.AdvertisedServerCapabilities.Contains(
            "session-scoped-model-catalog",
            StringComparer.Ordinal);
    public Task<ModelsListInfo?> RequestSessionModelsListAsync(string sessionKey) =>
        _client.RequestSessionModelsListAsync(sessionKey);

    public Task SendChatMessageAsync(string message, string? sessionKey, string? sessionId, IReadOnlyList<ChatAttachment>? attachments = null) =>
        _client.SendChatMessageAsync(message, sessionKey, sessionId, attachments);

    public Task<ChatSendResult> SendChatMessageForRunAsync(
        string message,
        string? sessionKey,
        string? sessionId,
        IReadOnlyList<ChatAttachment>? attachments = null,
        string? idempotencyKey = null) =>
        _client.SendChatMessageForRunAsync(message, sessionKey, sessionId, attachments, idempotencyKey);

    public Task PatchSessionModelAsync(string sessionKey, string model) =>
        _client.PatchSessionAsync(sessionKey, new SessionPatch { Model = model });

    public Task PatchSessionConfirmedAsync(string sessionKey, SessionPatch patch, long connectionEpoch) =>
        _client.PatchSessionConfirmedAsync(sessionKey, patch, connectionEpoch);

    public Task ClearSessionModelAsync(string sessionKey) =>
        _client.PatchSessionAsync(sessionKey, new SessionPatch { Model = SessionPatch.Clear });

    public Task PatchSessionThinkingLevelAsync(string sessionKey, string thinkingLevel) =>
        _client.PatchSessionAsync(sessionKey, new SessionPatch { ThinkingLevel = thinkingLevel });

    public Task ClearSessionThinkingLevelAsync(string sessionKey) =>
        _client.PatchSessionAsync(sessionKey, new SessionPatch { ThinkingLevel = SessionPatch.Clear });

    public Task<CommandCatalog> ListCommandsAsync(CommandCatalogQuery? query = null) =>
        _client.ListCommandsAsync(query);

    public Task<SessionCreateResult> CreateSessionAsync(SessionCreateRequest request) =>
        _client.CreateSessionAsync(request);

    public Task<bool> ResetSessionAsync(string sessionKey) =>
        _client.ResetSessionAsync(sessionKey);

    public Task<SessionResetResult> ResetSessionDetailedAsync(string sessionKey) =>
        _client.ResetSessionDetailedAsync(sessionKey);

    public Task<bool> CompactSessionAsync(string sessionKey, int maxLines = 400) =>
        _client.CompactSessionAsync(sessionKey, maxLines);

    public Task<SessionCompactResult> CompactSessionDetailedAsync(string sessionKey) =>
        _client.CompactSessionDetailedAsync(sessionKey);

    public Task RequestSessionsAsync() =>
        _client.RequestSessionsAsync();

    public Task<JsonElement> RequestAgentIdentityAsync(string agentId) =>
        _client.SendWizardRequestAsync("agent.identity.get", new { agentId });

    public Task<ChatHistoryInfo> RequestChatHistoryAsync(string? sessionKey) =>
        _client.RequestChatHistoryAsync(sessionKey);
    public Task<ChatHistoryTerminalRun?> RequestChatHistoryQueueConfirmationAsync(string sessionKey, string sessionId,
        long connectionEpoch, CancellationToken cancellationToken) =>
        _client.RequestChatHistoryQueueConfirmationAsync(sessionKey, sessionId, connectionEpoch, cancellationToken);
    public Task<ChatHistoryInfo> RequestOlderChatHistoryAsync(string sessionKey, ChatHistoryPageRequest page) =>
        _client.RequestChatHistoryAsync(sessionKey, page: page);

    public long? ChatMessageReadConnectionEpoch => _client.SessionMutationConnectionEpoch;
    public object GatewayAuthorityIdentity => _client;
    public bool IsAgentsListUnsupported => _client.IsAgentsListUnsupported;
    public Task<SessionFileList> ListSessionFilesAsync(string sessionKey) =>
        // Ask only Gateways that advertise the method; hello fills the list before Connected is raised.
        _client.AdvertisedServerMethods.Contains("sessions.files.list", StringComparer.Ordinal)
            ? _client.ListSessionFilesAsync(sessionKey)
            : Task.FromResult(new SessionFileList { Key = sessionKey, IsSupported = false });
    public Task<ChatMessageReadResult> RequestChatMessageAsync(
        string sessionKey, string sessionId, string messageId, int maxChars,
        long expectedConnectionEpoch, CancellationToken cancellationToken) =>
        _client.RequestChatMessageAsync(sessionKey, sessionId, messageId, maxChars, expectedConnectionEpoch, cancellationToken);

    public Task<AssistantMediaResolutionResult> ResolveAssistantMediaAsync(
        string sessionKey,
        ChatMediaContentInfo media,
        CancellationToken cancellationToken = default) =>
        _client.ResolveAssistantMediaAsync(sessionKey, media, cancellationToken);

    public Task<SessionFileContent> GetSessionFileAsync(
        string sessionKey, string path, long expectedConnectionEpoch, CancellationToken cancellationToken) =>
        _client.ReadSessionFileAsync(sessionKey, path, expectedConnectionEpoch, cancellationToken);

#if OPENCLAW_TRAY_TESTS
    // The test host has no WinRT launcher; tests inject one through the constructor.
    private static Task<bool> LaunchWithDefaultBrowserAsync(Uri uri) => Task.FromResult(false);
#else
    private static async Task<bool> LaunchWithDefaultBrowserAsync(Uri uri) =>
        await global::Windows.System.Launcher.LaunchUriAsync(uri);
#endif

    public Task<AssistantFileDownloadStatus> DownloadAssistantFileAsync(
        string sessionKey,
        ChatMediaContentInfo media,
        CancellationToken cancellationToken = default) =>
        AssistantFileDownloadLauncher.DownloadAsync(
            ct => _client.ResolveAssistantFileDownloadUriAsync(sessionKey, media, ct),
            _launchUri,
            cancellationToken);

    public bool CanUndoSkillChanges => _client.CanUndoSkillWorkshopReview;

    public async Task<ChatSkillUndoOutcome> UndoSkillChangesAsync(
        ChatSkillChangeNotice notice, CancellationToken cancellationToken)
    {
        if (_client.SessionMutationConnectionEpoch is not { } epoch)
            return ChatSkillUndoOutcome.Failed;
        try
        {
            return await _client.UndoSkillWorkshopReviewAsync(notice.AgentId, notice.RunId, epoch, cancellationToken)
                    .ConfigureAwait(false) == SkillWorkshopUndoStatus.Undone
                ? ChatSkillUndoOutcome.Undone
                : ChatSkillUndoOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Logger.Warn($"[ChatBridge] skills.workshop.undo failed ({ex.GetType().Name}).");
            return ChatSkillUndoOutcome.Failed;
        }
    }

    public Task SendChatAbortAsync(string runId, string? sessionKey = null) => _client.SendChatAbortAsync(runId, sessionKey);

    public Task ResolveExecApprovalAsync(string approvalId, string decision) =>
        _client.ResolveExecApprovalAsync(approvalId, decision);

    public event EventHandler<ConnectionStatus>? StatusChanged;
    public event EventHandler<SessionInfo[]>? SessionsUpdated;
    public event EventHandler<SessionUsageSnapshot>? SessionUsageSnapshotUpdated;
    public event EventHandler<SessionListChange>? SessionListChanged;
    public event EventHandler<SessionCommandResult>? SessionCommandCompleted;
    public event EventHandler<ChatMessageInfo>? ChatMessageReceived;
    public event EventHandler<AgentEventInfo>? AgentEventReceived;
    public event EventHandler<ModelsListInfo>? ModelsListUpdated;
    public event EventHandler? ModelCatalogInvalidated;
    public event EventHandler? PluginCapabilitiesUpdated;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _client.StatusChanged -= _statusChangedHandler;
        _client.SessionsUpdated -= _sessionsUpdatedHandler;
        _client.SessionUsageSnapshotUpdated -= _sessionUsageSnapshotUpdatedHandler;
        _client.SessionListChanged -= _sessionListChangedHandler;
        _client.SessionCommandCompleted -= _sessionCommandCompletedHandler;
        _client.ChatMessageReceived -= _chatMessageReceivedHandler;
        _client.AgentEventReceived -= _agentEventReceivedHandler;
        _client.ModelsListUpdated -= _modelsListUpdatedHandler;
        _client.ModelCatalogInvalidated -= _modelCatalogInvalidatedHandler;
        _client.PluginCapabilitiesUpdated -= _pluginCapabilitiesUpdatedHandler;
        _client.SelfProfileChanged -= _toolDetailsInvalidatedHandler;
        _toolDetailsProfile.Dispose();

        StatusChanged = null;
        ToolDetailsInvalidated = null;
        SessionsUpdated = null;
        SessionUsageSnapshotUpdated = null;
        SessionListChanged = null;
        SessionCommandCompleted = null;
        ChatMessageReceived = null;
        AgentEventReceived = null;
        ModelsListUpdated = null;
        ModelCatalogInvalidated = null;
        PluginCapabilitiesUpdated = null;
    }
}
