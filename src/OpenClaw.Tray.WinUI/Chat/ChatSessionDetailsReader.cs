// Identity-fenced data source and progress-card action owner for the chat Session details card.
// Other sections remain read-only; Gateway progress writes are capability- and scope-gated.
using System.Text.Json;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Cron;
using OpenClaw.Shared.Dashboards;
using OpenClaw.Shared.Sessions;
using OpenClawTray.Services;

namespace OpenClawTray.Chat;

internal enum ChatSessionDetailsReadState
{
    Loading,
    Available,
    Empty,
    Partial,
    Pending,
    Unsupported,
    Denied,
    Unavailable,
    Failed,
}

internal enum ChatSessionDetailsProgressActionState
{
    Idle,
    Refreshing,
    OutcomeUnconfirmed,
    Failed,
}

internal sealed record ChatSessionDetailsSection<T>(
    ChatSessionDetailsReadState State,
    T? Value = null) where T : class;

internal sealed record ChatSessionDetailsIdentity(
    string Type,
    string Id,
    string? PluginId = null,
    string? Domain = null,
    string? IdKind = null,
    string? AccountId = null,
    string? SenderKind = null,
    string? ActorType = null,
    string? Source = null);

internal sealed record ChatSessionDetailsPerson(
    string Role,
    string? Label,
    string? AvatarUrl,
    ChatSessionDetailsIdentity? Identity);

/// <summary>
/// Session People in web order: owner, creator, then listed participants. Entries with a display
/// identity are merged by it; an owner or creator without one stays attribution text.
/// </summary>
internal sealed record ChatSessionDetailsPeople(
    IReadOnlyList<ChatSessionDetailsPerson> People,
    int ListedParticipants,
    int? ParticipantCount)
{
    /// <summary>Participants the Gateway counts but did not list. Any makes the roster partial.</summary>
    internal int UnlistedParticipants => Math.Max(0, (ParticipantCount ?? 0) - ListedParticipants);

    /// <summary>Web parity: nothing to show without a person, an unlisted participant or an attribution.</summary>
    internal bool IsEmpty => UnlistedParticipants == 0
        && !People.Any(person => person.Identity is not null || person.Label is not null);

    /// <summary>Web parity: the viewer alone, with nothing unlisted and no identity-less owner or creator.</summary>
    internal bool IsSelfOnly(ChatSessionDetailsIdentity? viewer) =>
        viewer is not null && UnlistedParticipants == 0 && People.Count == 1 && People[0].Identity == viewer;
}

internal sealed record ChatSessionDetailsChildren(
    IReadOnlyList<ChatThread> Rows,
    bool IsComplete);

internal sealed record ChatSessionDetailsDiff(int Additions, int Deletions);

internal sealed record ChatSessionDetailsProcess(
    string Name,
    string Status,
    long StartedAt,
    long? EndedAt);

internal sealed record ChatSessionDetailsProcesses(
    IReadOnlyList<ChatSessionDetailsProcess> Rows,
    bool IsTruncated);

internal sealed record ChatSessionDetailsArtifact(
    string Id,
    string Title,
    string Type,
    string? MimeType,
    long? SizeBytes);

internal sealed record ChatSessionDetailsOutputs(
    IReadOnlyList<ChatSessionDetailsArtifact> Artifacts,
    bool IsComplete);

internal sealed record ChatSessionDetailsAutomations(
    IReadOnlyList<CronJob> Jobs,
    int? TotalCount,
    bool IsComplete);

internal sealed record ChatSessionDetailsSnapshot(
    string SessionKey,
    ChatSessionDetailsIdentity? Viewer,
    ChatSessionDetailsSection<ChatSessionDetailsPeople> People,
    ChatSessionDetailsSection<ChatSessionDetailsChildren> Children,
    ChatSessionDetailsSection<ChatSessionDetailsDiff> Diff,
    ChatSessionDetailsSection<ChatSessionDetailsProcesses> Processes,
    ChatSessionDetailsSection<ChatSessionDetailsOutputs> Outputs,
    ChatSessionDetailsSection<BoardProgressCard> Progress,
    ChatSessionDetailsSection<ChatSessionDetailsAutomations> Automations)
{
    internal ChatSessionDetailsProgressActionState ProgressActionState { get; init; }

    internal static ChatSessionDetailsSnapshot Loading(string sessionKey) => new(
        sessionKey,
        null,
        new(ChatSessionDetailsReadState.Loading),
        new(ChatSessionDetailsReadState.Loading),
        new(ChatSessionDetailsReadState.Loading),
        new(ChatSessionDetailsReadState.Loading),
        new(ChatSessionDetailsReadState.Loading),
        new(ChatSessionDetailsReadState.Loading),
        new(ChatSessionDetailsReadState.Loading));

    /// <summary>Some section has rows to show, which makes the header Details toggle available.</summary>
    internal bool HasContent =>
        People.Value is { } people && !people.IsEmpty && !people.IsSelfOnly(Viewer)
        || Diff.Value is { } diff && (diff.Additions > 0 || diff.Deletions > 0)
        || Children.Value?.Rows.Count > 0
        || Processes.Value?.Rows.Any(process =>
            string.Equals(process.Status, "running", StringComparison.Ordinal)) == true
        || Outputs.Value?.Artifacts.Count > 0
        || Progress.Value is not null || Progress.State == ChatSessionDetailsReadState.Denied
        || Automations.Value?.Jobs.Count > 0 || Automations.State == ChatSessionDetailsReadState.Denied;
}

/// <summary>
/// Loads Gateway-advertised details for the selected session and owns guarded progress-card actions.
/// Every completion is fenced to profile, connection, physical session, reset, and current history.
/// </summary>
internal sealed class ChatSessionDetailsReader : IDisposable
{
    private static readonly TimeSpan DefaultReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProgressRefreshBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EventRefreshDebounce = TimeSpan.FromMilliseconds(250);
    private const int RequestTimeoutMs = 15_000;
    private const int SessionPageSize = 100;
    private const int AutomationPageSize = 200;
    private const int MaximumPages = 100;
    private static readonly TimeSpan DiffPollInterval = TimeSpan.FromMilliseconds(500);
    private const int MaximumDiffPollAttempts = 5;
    // The web Processes panel re-reads every minute because process events may be dropped.
    private const int DefaultProcessRefreshMs = 60_000;
    private const string ProcessRefreshVariable = "OPENCLAW_SESSION_DETAILS_PROCESS_REFRESH_MS";

    internal enum DetailsSection { People, Children, Diff, Processes, Outputs, Progress, Automations }

    private readonly TimeSpan _processRefreshInterval;
    private readonly TimeSpan _readBudget;
    private readonly object _gate = new();
    private readonly int[] _sectionGenerations = new int[Enum.GetValues<DetailsSection>().Length];
    private readonly HashSet<DetailsSection> _pendingInvalidations = [];
    private readonly HashSet<DetailsSection> _deferredInvalidations = [];
    private CancellationTokenSource? _activeRead;
    private CancellationTokenSource? _invalidationDebounce;
    private CancellationTokenSource? _processRefresh;
    private ChatSessionDetailsSnapshot? _snapshot;
    private string? _identity;
    private IOperatorGatewayClient? _eventOperatorClient;
    private IBoardGatewayClient? _eventBoardClient;
    private EventHandler<SessionListChange>? _sessionListChangedHandler;
    private EventHandler<SessionListChange>? _sessionProcessesChangedHandler;
    private EventHandler<JsonElement>? _cronEventHandler;
    private EventHandler? _cronInventoryChangedHandler;
    private EventHandler<BoardProgressChangedEvent>? _progressChangedHandler;
    private string? _progressRefreshScope;
    private string? _progressRefreshKey;
    private bool _visible;
    private bool _restartAfterRead;
    private bool _disposed;

    /// <param name="processRefreshInterval">
    /// Test seam; otherwise <c>OPENCLAW_SESSION_DETAILS_PROCESS_REFRESH_MS</c> (at least 250) or one minute.
    /// </param>
    /// <param name="readBudget">Test seam for the whole-read ceiling; otherwise 30 seconds.</param>
    internal ChatSessionDetailsReader(TimeSpan? processRefreshInterval = null, TimeSpan? readBudget = null)
    {
        _processRefreshInterval = processRefreshInterval
            ?? (int.TryParse(Environment.GetEnvironmentVariable(ProcessRefreshVariable), out var ms) && ms >= 250
                ? TimeSpan.FromMilliseconds(ms)
                : TimeSpan.FromMilliseconds(DefaultProcessRefreshMs));
        _readBudget = readBudget ?? DefaultReadBudget;
    }

    internal ChatSessionDetailsSnapshot? Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    internal bool HasScheduledProcessRefresh
    {
        get { lock (_gate) return _processRefresh is { IsCancellationRequested: false }; }
    }

    internal event EventHandler? Changed;

    internal bool CanRefreshProgress => CaptureProgressActionContext(refresh: true) is not null;

    internal bool CanClearProgress => CaptureProgressActionContext(refresh: false) is not null;

    internal ChatSessionDetailsProgressActionState ProgressActionState =>
        Snapshot?.ProgressActionState ?? ChatSessionDetailsProgressActionState.Idle;

    internal void RefreshProgress()
    {
        ProgressActionContext? context;
        lock (_gate)
        {
            if (_snapshot?.ProgressActionState == ChatSessionDetailsProgressActionState.Refreshing
                || (context = CaptureProgressActionContextLocked(refresh: true)) is null)
                return;
            if (!string.Equals(_progressRefreshScope, context.RefreshScope, StringComparison.Ordinal)
                || _progressRefreshKey is null)
            {
                _progressRefreshScope = context.RefreshScope;
                _progressRefreshKey = Guid.NewGuid().ToString("N");
            }
            context = context with { IdempotencyKey = _progressRefreshKey };
            _snapshot = _snapshot! with
            {
                ProgressActionState = ChatSessionDetailsProgressActionState.Refreshing,
            };
        }
        Changed?.Invoke(this, EventArgs.Empty);
        _ = RefreshProgressAsync(context);
    }

    internal void ClearProgress()
    {
        ProgressActionContext? context;
        lock (_gate)
        {
            if (_snapshot?.ProgressActionState == ChatSessionDetailsProgressActionState.Refreshing
                || (context = CaptureProgressActionContextLocked(refresh: false)) is null)
                return;
            context = context with { ExpectedRevision = _snapshot!.Progress.Value!.Revision };
            _snapshot = _snapshot! with
            {
                ProgressActionState = ChatSessionDetailsProgressActionState.Refreshing,
            };
        }
        Changed?.Invoke(this, EventArgs.Empty);
        _ = ClearProgressAsync(context);
    }

    /// <summary>
    /// Binds the reader to the rendered session. <paramref name="sourceCurrent"/> is also called from
    /// background completions, so it must be thread-safe and must not touch WinUI objects.
    /// </summary>
    internal void Bind(
        OpenClawChatDataProvider? provider,
        ChatThread? thread,
        bool visible,
        Func<bool> sourceCurrent)
    {
        ArgumentNullException.ThrowIfNull(sourceCurrent);
        var client = provider?.OperatorClient;
        var epoch = provider?.ToolOutputConnectionEpoch;
        var profile = provider?.ToolDetailsProfileState ?? default;
        var sessionId = thread is null || provider is null ? null : provider.GetSessionId(thread.Id);
        var reset = thread is null || provider is null ? 0 : provider.GetResetGeneration(thread.Id);
        var identity = thread is null || provider is null || epoch is null || !profile.IsAvailable
            || string.IsNullOrWhiteSpace(sessionId)
            ? null
            : string.Join('\u001f', thread.Id, sessionId, reset, epoch.Value, profile.Revision);
        var current = identity is not null && sourceCurrent();
        BindEventSources(current && visible ? client : null, current && visible ? provider?.BoardClient : null);

        CancellationTokenSource? cancel = null;
        CancellationTokenSource? cancelDebounce = null;
        CancellationTokenSource? cancelRefresh = null;
        var start = false;
        lock (_gate)
        {
            if (_disposed) return;
            var wasVisible = _visible;
            var sourceWasCurrent = _sourceCurrent?.Invoke() == true;
            _provider = provider;
            _thread = thread;
            _sessionId = sessionId;
            _sourceCurrent = sourceCurrent;
            if (!string.Equals(_identity, identity, StringComparison.Ordinal))
            {
                _identity = identity;
                for (var index = 0; index < _sectionGenerations.Length; index++)
                    _sectionGenerations[index]++;
                _snapshot = identity is not null && thread is not null
                    ? ChatSessionDetailsSnapshot.Loading(thread.Id) with
                    {
                        Viewer = provider?.AuthenticatedProfileId is { Length: > 0 } profileId
                            ? new ChatSessionDetailsIdentity("profile", profileId)
                            : null,
                    }
                    : null;
                cancel = _activeRead;
                _activeRead = null;
                _progressRefreshScope = null;
                _progressRefreshKey = null;
                _pendingInvalidations.Clear();
                _deferredInvalidations.Clear();
                cancelDebounce = _invalidationDebounce;
                _invalidationDebounce = null;
                cancelRefresh = _processRefresh;
                _processRefresh = null;
            }
            else if (current && visible && (!wasVisible || !sourceWasCurrent) && _snapshot is { } currentSnapshot)
            {
                _snapshot = MarkAllLoading(currentSnapshot);
                if (_activeRead is not null)
                    _restartAfterRead = true;
                else
                    start = true;
            }
            _visible = visible && current;
            if (!_visible)
            {
                cancel ??= _activeRead;
                if (_activeRead is not null)
                    _restartAfterRead = true;
                cancelDebounce ??= _invalidationDebounce;
                _invalidationDebounce = null;
                cancelRefresh ??= _processRefresh;
                _processRefresh = null;
                _pendingInvalidations.Clear();
                _deferredInvalidations.Clear();
            }
            else if (_activeRead?.IsCancellationRequested == true)
                _restartAfterRead = true;
            else if (_activeRead is null && _snapshot is { } readSnapshot && HasUnsettled(readSnapshot))
            {
                start = true;
            }
        }
        Cancel(cancelDebounce);
        Cancel(cancelRefresh);
        Cancel(cancel);
        if (cancel is not null) Changed?.Invoke(this, EventArgs.Empty);
        if (!start || provider is null || thread is null || client is null || epoch is null || identity is null)
            return;

        Start(provider, thread, sessionId!, epoch.Value, profile, identity, sourceCurrent);
    }

    private void Start(
        OpenClawChatDataProvider provider,
        ChatThread thread,
        string sessionId,
        long epoch,
        ChatToolDetailsProfileState profile,
        string identity,
        Func<bool> sourceCurrent)
    {
        var lifetime = new CancellationTokenSource(_readBudget);
        lock (_gate)
        {
            if (_disposed || !_visible || !string.Equals(_identity, identity, StringComparison.Ordinal)
                || _activeRead is not null)
            {
                lifetime.Dispose();
                return;
            }
            _activeRead = lifetime;
            _restartAfterRead = false;
        }
        _ = LoadAsync(provider, thread, sessionId, epoch, profile, identity, sourceCurrent, lifetime);
    }

    private async Task LoadAsync(
        OpenClawChatDataProvider provider,
        ChatThread thread,
        string sessionId,
        long epoch,
        ChatToolDetailsProfileState profile,
        string identity,
        Func<bool> sourceCurrent,
        CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        var client = provider.OperatorClient;
        var board = provider.BoardClient;
        if (client is null)
        {
            Set(identity, lifetime, sourceCurrent, snapshot => snapshot with
            {
                People = Unsupported<ChatSessionDetailsPeople>(),
                Children = Unsupported<ChatSessionDetailsChildren>(),
                Diff = Unsupported<ChatSessionDetailsDiff>(),
                Processes = Unsupported<ChatSessionDetailsProcesses>(),
                Outputs = Unsupported<ChatSessionDetailsOutputs>(),
                Progress = Unsupported<BoardProgressCard>(),
                Automations = Unsupported<ChatSessionDetailsAutomations>(),
            });
            Finish(identity, lifetime, sourceCurrent);
            return;
        }

        var pending = Snapshot;
        if (pending is null)
        {
            Finish(identity, lifetime, sourceCurrent);
            return;
        }
        using var slots = new SemaphoreSlim(4);
        var tasks = new List<Task>(7);
        if (pending.People.State == ChatSessionDetailsReadState.Loading)
            tasks.Add(ReadSectionAsync(DetailsSection.People,
                ct => ReadPeopleAsync(client, thread, epoch, ct),
                (section, generation) => Set(identity, lifetime, sourceCurrent, DetailsSection.People, generation,
                    snapshot => snapshot with { People = section }),
                slots, token));
        if (pending.Children.State == ChatSessionDetailsReadState.Loading)
            tasks.Add(ReadSectionAsync(DetailsSection.Children,
                ct => ReadChildrenAsync(client, thread, epoch, ct),
                (section, generation) => Set(identity, lifetime, sourceCurrent, DetailsSection.Children, generation,
                    snapshot => snapshot with { Children = section }),
                slots, token));
        if (pending.Diff.State == ChatSessionDetailsReadState.Loading)
            tasks.Add(ReadSectionAsync(DetailsSection.Diff,
                ct => ReadDiffAsync(client, thread, epoch, ct),
                (section, generation) =>
                {
                    // Like the web, a computing or failed re-read keeps the last counts, and computing polls again.
                    Set(identity, lifetime, sourceCurrent, DetailsSection.Diff, generation, snapshot => snapshot with
                    {
                        Diff = section is { Value: null, State: ChatSessionDetailsReadState.Pending
                            or ChatSessionDetailsReadState.Failed or ChatSessionDetailsReadState.Unavailable }
                            ? section with { Value = snapshot.Diff.Value }
                            : section,
                    });
                    if (section.State == ChatSessionDetailsReadState.Pending)
                        InvalidateSection(DetailsSection.Diff, () => sourceCurrent()
                            && _sectionGenerations[(int)DetailsSection.Diff] == generation
                            && string.Equals(_identity, identity, StringComparison.Ordinal));
                },
                slots, token));
        if (pending.Processes.State == ChatSessionDetailsReadState.Loading)
            tasks.Add(ReadSectionAsync(DetailsSection.Processes,
                ct => ReadProcessesAsync(client, thread, sessionId, epoch, ct),
                (section, generation) =>
                {
                    // Like the web, a failed re-read keeps the last rows; only a denial clears them.
                    Set(identity, lifetime, sourceCurrent, DetailsSection.Processes, generation, snapshot => snapshot with
                    {
                        Processes = section is { Value: null, State: ChatSessionDetailsReadState.Failed
                            or ChatSessionDetailsReadState.Unavailable }
                            ? section with { Value = snapshot.Processes.Value }
                            : section,
                    });
                    ScheduleProcessRefresh(identity, section.State, generation, sourceCurrent);
                },
                slots, token));
        if (pending.Outputs.State == ChatSessionDetailsReadState.Loading)
            tasks.Add(ReadSectionAsync(DetailsSection.Outputs,
                ct => ReadOutputsAsync(client, thread, epoch, ct),
                (section, generation) => Set(identity, lifetime, sourceCurrent, DetailsSection.Outputs, generation,
                    snapshot => snapshot with { Outputs = section }),
                slots, token));
        if (pending.Progress.State == ChatSessionDetailsReadState.Loading)
            tasks.Add(ReadSectionAsync(DetailsSection.Progress,
                ct => ReadProgressAsync(board, thread, epoch, ct),
                (section, generation) => Set(identity, lifetime, sourceCurrent, DetailsSection.Progress, generation,
                    snapshot => snapshot with { Progress = section }),
                slots, token));
        if (pending.Automations.State == ChatSessionDetailsReadState.Loading)
            tasks.Add(ReadSectionAsync(DetailsSection.Automations,
                ct => ReadAutomationsAsync(client, thread, epoch, ct),
                (section, generation) => Set(identity, lifetime, sourceCurrent, DetailsSection.Automations, generation,
                    snapshot => snapshot with { Automations = section }),
                slots, token));
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            Finish(identity, lifetime, sourceCurrent);
        }
    }

    private async Task ReadSectionAsync<T>(
        DetailsSection detailSection,
        Func<CancellationToken, Task<ChatSessionDetailsSection<T>>> read,
        Action<ChatSessionDetailsSection<T>, int> publish,
        SemaphoreSlim slots,
        CancellationToken cancellationToken) where T : class
    {
        var generation = ReadGeneration(detailSection);
        try
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var section = await read(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                publish(section, generation);
            }
            finally
            {
                slots.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            publish(Failure<T>(ex), generation);
        }
    }

    private static async Task<ChatSessionDetailsSection<ChatSessionDetailsPeople>> ReadPeopleAsync(
        IOperatorGatewayClient client, ChatThread thread, long epoch, CancellationToken token)
    {
        if (!CanRead(client, "sessions.describe"))
            return Unsupported<ChatSessionDetailsPeople>();
        var parameters = SessionParameters("key", thread.Id, thread.AgentId);
        parameters["includeDerivedTitles"] = true;
        var payload = await RequestAsync(client, "sessions.describe", parameters,
            epoch, token).ConfigureAwait(false);
        if (!payload.TryGetProperty("session", out var session) || session.ValueKind == JsonValueKind.Null)
            return new(ChatSessionDetailsReadState.Empty);
        if (session.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The Gateway returned an invalid session description.");
        var people = ParsePeople(session);
        return new(people.IsEmpty ? ChatSessionDetailsReadState.Empty : ChatSessionDetailsReadState.Available, people);
    }

    private async Task<ChatSessionDetailsSection<ChatSessionDetailsChildren>> ReadChildrenAsync(
        IOperatorGatewayClient client, ChatThread thread, long epoch, CancellationToken token)
    {
        if (!CanRead(client, "sessions.list"))
            return Unsupported<ChatSessionDetailsChildren>();
        var loaded = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        var offset = 0;
        int? total = null;
        var complete = false;
        for (var pageNumber = 0; pageNumber < MaximumPages; pageNumber++)
        {
            token.ThrowIfCancellationRequested();
            SessionListPage page;
            try
            {
                // spawnedBy is the scope; an agent filter would hide children owned by another agent.
                page = await client.ListSessionsPageOnConnectionAsync(new SessionListQuery
                {
                    SpawnedBy = thread.Id,
                    IncludeGlobal = false,
                    Limit = SessionPageSize,
                    Offset = offset,
                }, epoch, RequestTimeoutMs, token).ConfigureAwait(false);
            }
            catch (Exception) when (pageNumber > 0 && !token.IsCancellationRequested)
            {
                // Keep the pages already read; the roster stays marked incomplete. Budget expiry or a rebind
                // cancels the whole read instead, and the section then reports unavailable like every other one.
                break;
            }
            if (!page.IsSupported)
                return Unsupported<ChatSessionDetailsChildren>();
            foreach (var row in page.Sessions)
            {
                if (!string.IsNullOrWhiteSpace(row.Key))
                    loaded[row.Key] = row;
            }
            total = page.TotalCount ?? total;
            if (total is { } count && loaded.Count >= count)
            {
                complete = true;
                break;
            }
            if (!page.HasMore)
            {
                // Without paging metadata only a short page proves the roster ended.
                complete = total is null && (page.HasPagingMetadata || page.Sessions.Count < SessionPageSize);
                break;
            }
            var next = page.NextOffset ?? (offset + page.Sessions.Count);
            if (next <= offset || page.Sessions.Count == 0)
                break;
            offset = next;
        }
        var rows = loaded.Values.ToArray();
        var titles = SessionTitleFormatter.FormatUnique(rows);
        // Paging counts every spawned row; the roster keeps only the subagents every consumer displays.
        // These detached rows came from sessions.list on the captured connection, not event tracking.
        var children = rows.Select((row, index) =>
                ChatSnapshotProjector.ToThread(row, titles[index]) with { IsGatewayListed = true })
            .Where(child => ChatSubagentPresentation.IsDirectSubagent(child, thread.Id))
            .ToArray();
        var result = new ChatSessionDetailsChildren(children, complete);
        return new(children.Length == 0 && complete
            ? ChatSessionDetailsReadState.Empty
            : complete ? ChatSessionDetailsReadState.Available : ChatSessionDetailsReadState.Partial, result);
    }

    private static async Task<ChatSessionDetailsSection<ChatSessionDetailsDiff>> ReadDiffAsync(
        IOperatorGatewayClient client, ChatThread thread, long epoch, CancellationToken token)
    {
        if (!CanRead(client, "sessions.diff"))
            return Unsupported<ChatSessionDetailsDiff>();
        for (var attempt = 0; attempt < MaximumDiffPollAttempts; attempt++)
        {
            var parameters = SessionParameters("sessionKey", thread.Id, thread.AgentId);
            parameters["scope"] = "uncommitted";
            parameters["summaryOnly"] = true;
            parameters["poll"] = true;
            var payload = await RequestAsync(client, "sessions.diff", parameters,
                epoch, token).ConfigureAwait(false);
            if (ReadBool(payload, "computing") == true)
            {
                await Task.Delay(DiffPollInterval, token).ConfigureAwait(false);
                continue;
            }
            // The web hides the counts when the Gateway reports why they are unavailable.
            if (ReadString(payload, "unavailableReason") is not null)
                return new(ChatSessionDetailsReadState.Empty);
            var diff = new ChatSessionDetailsDiff(ReadInt(payload, "additions") ?? 0, ReadInt(payload, "deletions") ?? 0);
            return new(diff.Additions == 0 && diff.Deletions == 0
                ? ChatSessionDetailsReadState.Empty : ChatSessionDetailsReadState.Available, diff);
        }
        // Each read polls a bounded number of times so other sections' refreshes are not held back;
        // the publish step starts the next read while the summary is still computing.
        return new(ChatSessionDetailsReadState.Pending);
    }

    private static async Task<ChatSessionDetailsSection<ChatSessionDetailsProcesses>> ReadProcessesAsync(
        IOperatorGatewayClient client, ChatThread thread, string sessionId, long epoch, CancellationToken token)
    {
        if (!CanRead(client, "sessions.processes.list"))
            return Unsupported<ChatSessionDetailsProcesses>();
        var payload = await RequestAsync(client, "sessions.processes.list",
            SessionParameters("key", thread.Id, thread.AgentId), epoch, token).ConfigureAwait(false);
        // Rows from a replaced session are not this session's rows, so they must not be kept.
        if (!string.Equals(ReadString(payload, "sessionId"), sessionId, StringComparison.Ordinal))
            return new(ChatSessionDetailsReadState.Unavailable, new ChatSessionDetailsProcesses([], false));
        return ParseProcesses(payload);
    }

    internal static ChatSessionDetailsSection<ChatSessionDetailsProcesses> ParseProcesses(JsonElement payload)
    {
        if (!payload.TryGetProperty("processes", out var processes) || processes.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The Gateway returned an invalid process list.");
        var rows = new List<ChatSessionDetailsProcess>();
        var malformedRows = false;
        foreach (var process in processes.EnumerateArray())
        {
            var name = ReadString(process, "name");
            var status = ReadString(process, "status");
            var startedAt = ReadLong(process, "startedAt");
            if (name is null || status is null || startedAt is null)
            {
                malformedRows = true;
                continue;
            }
            rows.Add(new ChatSessionDetailsProcess(name, status, startedAt.Value, ReadLong(process, "endedAt")));
        }
        var result = new ChatSessionDetailsProcesses(rows, ReadBool(payload, "truncated") == true);
        var partial = result.IsTruncated || malformedRows;
        return new(rows.Count == 0 && !partial ? ChatSessionDetailsReadState.Empty
            : partial ? ChatSessionDetailsReadState.Partial : ChatSessionDetailsReadState.Available, result);
    }

    private static async Task<ChatSessionDetailsSection<ChatSessionDetailsOutputs>> ReadOutputsAsync(
        IOperatorGatewayClient client, ChatThread thread, long epoch, CancellationToken token)
    {
        if (!CanRead(client, "artifacts.list"))
            return Unsupported<ChatSessionDetailsOutputs>();
        var parameters = SessionParameters("sessionKey", thread.Id, thread.AgentId);
        parameters["messageRole"] = "assistant";
        var payload = await RequestAsync(client, "artifacts.list", parameters, epoch, token).ConfigureAwait(false);
        return ParseOutputs(payload);
    }

    internal static ChatSessionDetailsSection<ChatSessionDetailsOutputs> ParseOutputs(JsonElement payload)
    {
        if (!payload.TryGetProperty("artifacts", out var artifacts) || artifacts.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The Gateway returned an invalid artifact list.");
        var rows = new List<ChatSessionDetailsArtifact>();
        var malformedRows = false;
        foreach (var artifact in artifacts.EnumerateArray())
        {
            var id = ReadString(artifact, "id");
            var title = ReadString(artifact, "title");
            var type = ReadString(artifact, "type");
            if (id is null || title is null || type is null)
            {
                malformedRows = true;
                continue;
            }
            rows.Add(new ChatSessionDetailsArtifact(id, title, type,
                ReadString(artifact, "mimeType"), ReadLong(artifact, "sizeBytes")));
        }
        var complete = (!payload.TryGetProperty("nextCursor", out var cursor) || cursor.ValueKind != JsonValueKind.String)
            && !malformedRows;
        var result = new ChatSessionDetailsOutputs(rows, complete);
        return new(rows.Count == 0 && complete ? ChatSessionDetailsReadState.Empty
            : complete ? ChatSessionDetailsReadState.Available : ChatSessionDetailsReadState.Partial, result);
    }

    private static async Task<ChatSessionDetailsSection<BoardProgressCard>> ReadProgressAsync(
        IBoardGatewayClient? board, ChatThread thread, long epoch, CancellationToken token)
    {
        if (board is null || !BoardAccessPolicy.CanReadProgress(board))
            return Unsupported<BoardProgressCard>();
        var target = ProgressCardSessionIdentity.Resolve(
            new BoardSessionTarget(thread.Id, thread.AgentId), board.SessionDefaults);
        var card = await board.GetProgressCardOnConnectionAsync(
            target, epoch, RequestTimeoutMs, token).ConfigureAwait(false);
        return card is null
            ? new(ChatSessionDetailsReadState.Empty)
            : new(ChatSessionDetailsReadState.Available, card);
    }

    private static async Task<ChatSessionDetailsSection<ChatSessionDetailsAutomations>> ReadAutomationsAsync(
        IOperatorGatewayClient client, ChatThread thread, long epoch, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(thread.AgentId) || !CanRead(client, "cron.list"))
            return Unsupported<ChatSessionDetailsAutomations>();
        var jobs = new Dictionary<string, CronJob>(StringComparer.Ordinal);
        var offset = 0;
        int? total = null;
        var complete = false;
        for (var pageNumber = 0; pageNumber < MaximumPages; pageNumber++)
        {
            token.ThrowIfCancellationRequested();
            CronListPage page;
            try
            {
                page = await client.ListCronJobsOnConnectionAsync(new CronListQuery
                {
                    SessionKey = thread.Id,
                    SessionAgentId = thread.AgentId,
                    Enabled = CronEnabledFilter.All,
                    SortBy = CronSortBy.Name,
                    Limit = AutomationPageSize,
                    Offset = offset,
                }, epoch, RequestTimeoutMs, token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (GatewayRequestErrors.Code(ex) == "INVALID_REQUEST")
            {
                // Only a rejection of a session-scoped filter is a compatibility signal.
                if (!ex.Message.Contains("sessionKey", StringComparison.OrdinalIgnoreCase)
                    && !ex.Message.Contains("sessionAgentId", StringComparison.OrdinalIgnoreCase))
                    return Failure<ChatSessionDetailsAutomations>(ex);
                return Unsupported<ChatSessionDetailsAutomations>();
            }
            foreach (var job in page.Jobs)
                jobs[job.Id] = job;
            if (page.HasPagingMetadata)
                total = page.Total ?? total;
            if (page.HasPagingMetadata && total is { } count && jobs.Count >= count)
            {
                complete = true;
                break;
            }
            if (!page.HasMore)
            {
                complete = page.HasPagingMetadata;
                break;
            }
            var next = page.NextOffset ?? (offset + page.Jobs.Count);
            if (next <= offset || page.Jobs.Count == 0)
                break;
            offset = next;
        }
        var rows = jobs.Values.OrderBy(job => job.DisplayName ?? job.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var result = new ChatSessionDetailsAutomations(rows, total, complete);
        return new(rows.Length == 0 && complete
            ? ChatSessionDetailsReadState.Empty
            : complete ? ChatSessionDetailsReadState.Available : ChatSessionDetailsReadState.Partial, result);
    }

    private static async Task<JsonElement> RequestAsync(
        IOperatorGatewayClient client, string method, object parameters, long epoch, CancellationToken token)
    {
        var payload = await client.SendWizardRequestOnConnectionAsync(
            method, parameters, epoch, RequestTimeoutMs, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return payload;
    }

    private static Dictionary<string, object?> SessionParameters(string keyName, string sessionKey, string? agentId)
    {
        var parameters = new Dictionary<string, object?> { [keyName] = sessionKey };
        if (!string.IsNullOrWhiteSpace(agentId))
            parameters["agentId"] = agentId;
        return parameters;
    }

    private static bool CanRead(IOperatorGatewayClient client, string method)
    {
        var methods = client.AdvertisedServerMethods;
        var scopes = client.GrantedOperatorScopes;
        return methods.Count > 0 && methods.Contains(method, StringComparer.Ordinal)
            && scopes.Count > 0
            && (scopes.Contains(BoardAccessPolicy.ReadScope, StringComparer.Ordinal)
                || scopes.Contains(BoardAccessPolicy.WriteScope, StringComparer.Ordinal)
                || scopes.Contains(BoardAccessPolicy.AdminScope, StringComparer.Ordinal));
    }

    /// <summary>
    /// Projects the web People roster from a <c>sessions.describe</c> row. Listed participants without a
    /// display identity are counted but not shown; the owner and creator are always kept for attribution.
    /// </summary>
    internal static ChatSessionDetailsPeople ParsePeople(JsonElement session)
    {
        var people = new List<ChatSessionDetailsPerson>();
        if (session.TryGetProperty("owner", out var owner)
            && owner.ValueKind == JsonValueKind.Object
            && owner.TryGetProperty("actor", out var ownerActor)
            && ownerActor.ValueKind == JsonValueKind.Object)
            people.Add(ParsePerson("Owner", ownerActor));
        if (session.TryGetProperty("createdActor", out var creator) && creator.ValueKind == JsonValueKind.Object)
            people.Add(ParsePerson("Created by", creator));

        if (!session.TryGetProperty("expandedParticipants", out var roster) || roster.ValueKind != JsonValueKind.Array)
            session.TryGetProperty("participants", out roster);
        var listed = 0;
        if (roster.ValueKind == JsonValueKind.Array)
        {
            listed = roster.GetArrayLength();
            people.AddRange(roster.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object)
                .Select(item => ParsePerson("Participant", item))
                .Where(person => person.Identity is not null));
        }
        return new(MergePeople(people), listed, ReadInt(session, "participantCount"));
    }

    /// <summary>Web merge by display identity: the first position and role stay, a later label or avatar wins.</summary>
    private static IReadOnlyList<ChatSessionDetailsPerson> MergePeople(IEnumerable<ChatSessionDetailsPerson> people)
    {
        var merged = new List<ChatSessionDetailsPerson>();
        var positions = new Dictionary<ChatSessionDetailsIdentity, int>();
        foreach (var person in people)
        {
            if (person.Identity is null)
            {
                merged.Add(person);
            }
            else if (positions.TryGetValue(person.Identity, out var index))
            {
                merged[index] = merged[index] with
                {
                    Label = person.Label ?? merged[index].Label,
                    AvatarUrl = person.AvatarUrl ?? merged[index].AvatarUrl,
                };
            }
            else
            {
                positions.Add(person.Identity, merged.Count);
                merged.Add(person);
            }
        }
        return merged;
    }

    /// <summary>
    /// An untyped actor id is attribution text, not proof of a display identity. As on the web, an
    /// identity-less owner falls back to its id, then its actor type; a creator falls back to its id.
    /// </summary>
    private static ChatSessionDetailsPerson ParsePerson(string role, JsonElement person)
    {
        var identity = person.TryGetProperty("identity", out var value) ? ParseIdentity(value) : null;
        var label = ReadText(person, "label");
        if (identity is null)
            label ??= ReadText(person, "id") ?? (role == "Owner" ? ReadText(person, "type") : null);
        return new(role, label, ReadText(person, "avatarUrl"), identity);
    }

    private static ChatSessionDetailsIdentity? ParseIdentity(JsonElement identity)
    {
        var type = ReadString(identity, "type");
        if (type is null) return null;
        var id = ReadString(identity, "id");
        if (id is null) return null;
        return type switch
        {
            "profile" or "agent" => new(type, id),
            "remote" => new(type, id, ReadString(identity, "pluginId"),
                ReadString(identity, "domain"), ReadString(identity, "idKind")),
            "observation" => new(type, id,
                PluginId: ReadString(identity, "pluginId"),
                AccountId: ReadString(identity, "accountId"),
                SenderKind: ReadString(identity, "senderKind")),
            "legacy" => new(type, id,
                ActorType: ReadString(identity, "actorType"),
                Source: ReadString(identity, "source")),
            _ => null,
        };
    }

    private void Set(
        string identity,
        CancellationTokenSource lifetime,
        Func<bool> sourceCurrent,
        Func<ChatSessionDetailsSnapshot, ChatSessionDetailsSnapshot> update)
    {
        lock (_gate)
        {
            if (_disposed || !_visible || !ReferenceEquals(_activeRead, lifetime)
                || !string.Equals(_identity, identity, StringComparison.Ordinal)
                || !sourceCurrent() || _snapshot is null)
                return;
            _snapshot = update(_snapshot);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Set(
        string identity,
        CancellationTokenSource lifetime,
        Func<bool> sourceCurrent,
        DetailsSection section,
        int generation,
        Func<ChatSessionDetailsSnapshot, ChatSessionDetailsSnapshot> update)
    {
        lock (_gate)
        {
            if (_disposed || !_visible || !ReferenceEquals(_activeRead, lifetime)
                || !string.Equals(_identity, identity, StringComparison.Ordinal)
                || _sectionGenerations[(int)section] != generation
                || !sourceCurrent() || _snapshot is null)
                return;
            _snapshot = update(_snapshot);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private int ReadGeneration(DetailsSection section)
    {
        lock (_gate)
            return _sectionGenerations[(int)section];
    }

    private void Finish(string identity, CancellationTokenSource lifetime, Func<bool> sourceCurrent)
    {
        var restart = false;
        var changed = false;
        var resumeProcessPolling = false;
        var obsolete = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_activeRead, lifetime))
                obsolete = true;
            else
            {
                _activeRead = null;
                if (string.Equals(_identity, identity, StringComparison.Ordinal)
                    && _snapshot is { } snapshot && !_disposed)
                {
                    if (_visible && !sourceCurrent())
                    {
                        _visible = false;
                        _restartAfterRead = false;
                        _pendingInvalidations.Clear();
                        _deferredInvalidations.Clear();
                        if (HasUnsettled(snapshot))
                        {
                            _snapshot = MarkLoadingUnavailable(snapshot);
                            changed = true;
                        }
                    }
                    else if (_visible && _deferredInvalidations.Count > 0)
                    {
                        foreach (var section in _deferredInvalidations)
                        {
                            var updated = MarkSectionLoading(_snapshot, section);
                            if (updated is null || ReferenceEquals(updated, _snapshot))
                                continue;
                            _snapshot = updated;
                            _sectionGenerations[(int)section]++;
                            changed = true;
                        }
                        _deferredInvalidations.Clear();
                        _restartAfterRead = false;
                        restart = changed;
                    }
                    else if (_visible && _restartAfterRead)
                    {
                        _restartAfterRead = false;
                        restart = HasUnsettled(snapshot);
                    }
                    else if (_visible && lifetime.IsCancellationRequested && HasUnsettled(snapshot))
                    {
                        // An expired budget publishes no Processes result, so polling resumes here.
                        resumeProcessPolling = snapshot.Processes.State == ChatSessionDetailsReadState.Loading;
                        _snapshot = MarkLoadingUnavailable(snapshot);
                        changed = true;
                    }
                }
                else if (string.Equals(_identity, identity, StringComparison.Ordinal))
                    _restartAfterRead = false;
            }
        }
        lifetime.Dispose();
        if (obsolete) return;
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
        if (resumeProcessPolling) ScheduleProcessRefresh(identity, ChatSessionDetailsReadState.Unavailable);
        if (restart) _ = Task.Run(() => StartPending(identity));
    }

    private void StartPending(string identity)
    {
        OpenClawChatDataProvider? provider;
        ChatThread? thread;
        string? sessionId;
        Func<bool>? sourceCurrent;
        lock (_gate)
        {
            if (_disposed || !_visible || !string.Equals(_identity, identity, StringComparison.Ordinal))
                return;
            provider = _provider;
            thread = _thread;
            sessionId = _sessionId;
            sourceCurrent = _sourceCurrent;
        }
        if (provider is null || thread is null || sessionId is null || sourceCurrent is null) return;
        var epoch = provider.ToolOutputConnectionEpoch;
        var profile = provider.ToolDetailsProfileState;
        if (epoch is null || !profile.IsAvailable) return;
        Start(provider, thread, sessionId, epoch.Value, profile, identity, sourceCurrent);
    }

    private void BindEventSources(IOperatorGatewayClient? operatorClient, IBoardGatewayClient? boardClient)
    {
        IOperatorGatewayClient? oldOperator;
        IBoardGatewayClient? oldBoard;
        EventHandler<SessionListChange>? oldSessionHandler;
        EventHandler<SessionListChange>? oldProcessesHandler;
        EventHandler<JsonElement>? oldCronHandler;
        EventHandler? oldCronInventoryHandler;
        EventHandler<BoardProgressChangedEvent>? oldProgressHandler;
        lock (_gate)
        {
            if (ReferenceEquals(_eventOperatorClient, operatorClient)
                && ReferenceEquals(_eventBoardClient, boardClient))
                return;
            oldOperator = _eventOperatorClient;
            oldBoard = _eventBoardClient;
            oldSessionHandler = _sessionListChangedHandler;
            oldProcessesHandler = _sessionProcessesChangedHandler;
            oldCronHandler = _cronEventHandler;
            oldCronInventoryHandler = _cronInventoryChangedHandler;
            oldProgressHandler = _progressChangedHandler;
            _eventOperatorClient = operatorClient;
            _eventBoardClient = boardClient;
            _sessionListChangedHandler = operatorClient is null
                ? null
                : (_, change) => OnSessionListChanged(operatorClient, change);
            _sessionProcessesChangedHandler = operatorClient is null
                ? null
                : (_, change) => OnSessionProcessesChanged(operatorClient, change);
            _cronEventHandler = operatorClient is null
                ? null
                : (_, change) => OnCronEvent(operatorClient, change);
            _cronInventoryChangedHandler = operatorClient is null
                ? null
                : (_, _) => OnCronInventoryChanged(operatorClient);
            _progressChangedHandler = boardClient is null
                ? null
                : (_, change) => OnProgressCardChanged(boardClient, change);
        }

        if (oldOperator is not null)
        {
            if (oldSessionHandler is not null) oldOperator.SessionListChanged -= oldSessionHandler;
            if (oldProcessesHandler is not null) oldOperator.SessionProcessesChanged -= oldProcessesHandler;
            if (oldCronHandler is not null) oldOperator.CronEventReceived -= oldCronHandler;
            if (oldCronInventoryHandler is not null) oldOperator.CronInventoryChanged -= oldCronInventoryHandler;
        }
        if (oldBoard is not null && oldProgressHandler is not null)
            oldBoard.ProgressCardChanged -= oldProgressHandler;
        if (operatorClient is not null)
        {
            operatorClient.SessionListChanged += _sessionListChangedHandler;
            operatorClient.SessionProcessesChanged += _sessionProcessesChangedHandler;
            operatorClient.CronEventReceived += _cronEventHandler;
            operatorClient.CronInventoryChanged += _cronInventoryChangedHandler;
        }
        if (boardClient is not null)
            boardClient.ProgressCardChanged += _progressChangedHandler;
    }

    private void OnSessionListChanged(IOperatorGatewayClient client, SessionListChange change)
    {
        string? sessionKey;
        ChatSessionDetailsSnapshot? snapshot;
        lock (_gate)
        {
            if (!ReferenceEquals(_eventOperatorClient, client) || !_visible)
                return;
            sessionKey = _thread?.Id;
            snapshot = _snapshot;
        }
        if (sessionKey is null || snapshot is null)
            return;
        DetailsSection[] sections = string.Equals(change.SessionKey, sessionKey, StringComparison.Ordinal)
            && string.Equals(change.Reason, "cron-binding", StringComparison.Ordinal)
            ? [DetailsSection.Automations]
            : string.Equals(change.SessionKey, sessionKey, StringComparison.Ordinal)
            ? new[]
            {
                DetailsSection.People, DetailsSection.Children, DetailsSection.Diff,
                DetailsSection.Processes, DetailsSection.Outputs, DetailsSection.Progress,
            }
            : [DetailsSection.Children];
        ScheduleInvalidations(client, sections);
    }

    private void OnSessionProcessesChanged(IOperatorGatewayClient client, SessionListChange change)
    {
        string sessionKey;
        lock (_gate)
        {
            if (!ReferenceEquals(_eventOperatorClient, client) || !_visible || _thread is not { } thread)
                return;
            sessionKey = ProgressCardSessionIdentity.ScopedSessionArtifactKey(thread.Id, thread.AgentId);
        }
        // Bare keys belong to their agent, as in the web's conversation match.
        if (change.SessionKey is { } key && ProgressCardSessionIdentity.SameSession(
                ProgressCardSessionIdentity.ScopedSessionArtifactKey(key, change.AgentId), sessionKey))
            ScheduleInvalidations(client, [DetailsSection.Processes]);
    }

    private void OnCronInventoryChanged(IOperatorGatewayClient client)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_eventOperatorClient, client) || !_visible)
                return;
        }
        ScheduleInvalidations(client, [DetailsSection.Automations]);
    }

    private void OnProgressCardChanged(IBoardGatewayClient client, BoardProgressChangedEvent change)
    {
        ChatThread? thread;
        lock (_gate)
        {
            if (!ReferenceEquals(_eventBoardClient, client) || !_visible)
                return;
            thread = _thread;
        }
        if (thread is not null && ProgressCardEventMatchesThread(change.SessionKey, thread, client.SessionDefaults))
            ScheduleInvalidations(client, [DetailsSection.Progress]);
    }

    internal static bool ProgressCardEventMatchesThread(
        string? eventSessionKey, ChatThread thread, BoardSessionDefaults? defaults)
    {
        var target = ProgressCardSessionIdentity.Resolve(
            new BoardSessionTarget(thread.Id, thread.AgentId), defaults);
        return ProgressCardSessionIdentity.SameSession(eventSessionKey, target.WireKey);
    }

    private void OnCronEvent(IOperatorGatewayClient client, JsonElement change)
    {
        string? sessionKey;
        ChatSessionDetailsSnapshot? snapshot;
        lock (_gate)
        {
            if (!ReferenceEquals(_eventOperatorClient, client) || !_visible)
                return;
            sessionKey = _thread?.Id;
            snapshot = _snapshot;
        }
        if (sessionKey is null || snapshot is null || !IsRelevantCronEvent(change, sessionKey, snapshot))
            return;
        ScheduleInvalidations(client, [DetailsSection.Automations]);
    }

    private static bool IsRelevantCronEvent(
        JsonElement change, string sessionKey, ChatSessionDetailsSnapshot snapshot)
    {
        if (change.ValueKind != JsonValueKind.Object)
            return false;
        var jobId = ReadString(change, "jobId") ?? ReadString(change, "id");
        if (jobId is not null && snapshot.Automations.Value?.Jobs.Any(job => job.Id == jobId) == true)
            return true;
        if (change.TryGetProperty("sessionKey", out var eventSession)
            && eventSession.ValueKind == JsonValueKind.String
            && string.Equals(eventSession.GetString(), sessionKey, StringComparison.Ordinal))
            return true;
        return change.TryGetProperty("job", out var job)
            && job.ValueKind == JsonValueKind.Object
            && string.Equals(ReadString(job, "sessionKey"), sessionKey, StringComparison.Ordinal);
    }

    private ProgressActionContext? CaptureProgressActionContext(bool refresh)
    {
        lock (_gate)
            return CaptureProgressActionContextLocked(refresh);
    }

    private ProgressActionContext? CaptureProgressActionContextLocked(bool refresh)
    {
        if (_disposed || !_visible || _identity is null || _sourceCurrent?.Invoke() != true
            || _provider is not { BoardClient: { } board, ToolOutputConnectionEpoch: { } epoch } provider
            || !board.IsConnectedToGateway || _thread is not { } thread)
            return null;
        if (refresh
                ? !BoardAccessPolicy.CanRefreshProgress(board)
                : !BoardAccessPolicy.CanClearProgress(board) || _snapshot?.Progress.Value is not { Revision: > 0 })
            return null;

        var target = ProgressCardSessionIdentity.Resolve(
            new BoardSessionTarget(thread.Id, thread.AgentId), board.SessionDefaults);
        var scope = string.Join('\u001f', _identity, epoch, provider.AuthenticatedProfileId ?? "",
            provider.ToolDetailsProfileState.Revision, target.WireKey);
        return new(board, epoch, _identity, target, scope);
    }

    private async Task RefreshProgressAsync(ProgressActionContext context)
    {
        using var deadline = new CancellationTokenSource(ProgressRefreshBudget);
        BoardProgressRefreshReceipt receipt;
        try
        {
            receipt = await context.Client.RefreshProgressCardOnConnectionAsync(
                context.Target, context.IdempotencyKey!, context.ConnectionEpoch, RequestTimeoutMs, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (
            GatewayRequestErrors.DetailCode(ex) == GatewayRequestErrors.ProgressCardRefreshTerminal)
        {
            Logger.Debug("[ChatSessionDetails] progress refresh ended without updating the card.");
            if (SetProgressActionState(context, ChatSessionDetailsProgressActionState.Failed, clearRefreshKey: true))
                InvalidateProgressIfVisible(context.Client);
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug($"[ChatSessionDetails] progress refresh was not confirmed: {ex.GetType().Name}");
            SetProgressActionState(context, ChatSessionDetailsProgressActionState.OutcomeUnconfirmed);
            InvalidateProgressIfVisible(context.Client);
            return;
        }

        while (!deadline.IsCancellationRequested && IsProgressActionCurrent(context))
        {
            if (Snapshot?.Progress.Value is { Revision: var visibleRevision } && visibleRevision > receipt.Revision)
            {
                if (SetProgressActionState(context, ChatSessionDetailsProgressActionState.Idle, clearRefreshKey: true))
                    return;
                return;
            }

            try
            {
                var card = await context.Client.GetProgressCardOnConnectionAsync(
                    context.Target, context.ConnectionEpoch, RequestTimeoutMs, deadline.Token).ConfigureAwait(false);
                if (card is not null)
                    SetProgressObservation(context, card);
                if (card is { } updated && updated.Revision > receipt.Revision)
                {
                    SetProgressActionState(context, ChatSessionDetailsProgressActionState.Idle, clearRefreshKey: true);
                    return;
                }
                await Task.Delay(EventRefreshDebounce, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[ChatSessionDetails] progress refresh confirmation failed: {ex.GetType().Name}");
                break;
            }
        }

        if (SetProgressActionState(context, ChatSessionDetailsProgressActionState.OutcomeUnconfirmed))
            InvalidateProgressIfVisible(context.Client);
    }

    private async Task ClearProgressAsync(ProgressActionContext context)
    {
        // Clearing is a confirmed user action guarded by expectedRevision, so it is not cancelled when the
        // card hides or the session changes; SetProgressActionState drops a result that is no longer current.
        BoardProgressCard? currentCard;
        try
        {
            currentCard = await context.Client.ClearProgressCardOnConnectionAsync(
                context.Target, context.ExpectedRevision!.Value, context.ConnectionEpoch, RequestTimeoutMs)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Debug($"[ChatSessionDetails] progress clear was not confirmed: {ex.GetType().Name}");
            if (SetProgressActionState(context, ChatSessionDetailsProgressActionState.Failed))
                InvalidateProgress(context.Client);
            return;
        }

        if (currentCard is not null)
        {
            if (SetProgressActionState(context, ChatSessionDetailsProgressActionState.Failed))
                InvalidateProgressIfVisible(context.Client);
            return;
        }
        if (SetProgressActionState(context, ChatSessionDetailsProgressActionState.Idle))
            InvalidateProgressIfVisible(context.Client);
    }

    private bool IsProgressActionCurrent(ProgressActionContext context)
    {
        lock (_gate)
            return !_disposed
                && string.Equals(_identity, context.Identity, StringComparison.Ordinal)
                && ReferenceEquals(_provider?.BoardClient, context.Client)
                && _provider?.ToolOutputConnectionEpoch == context.ConnectionEpoch
                && _snapshot is not null;
    }

    private void SetProgressObservation(ProgressActionContext context, BoardProgressCard card)
    {
        var changed = false;
        lock (_gate)
        {
            if (_disposed || !string.Equals(_identity, context.Identity, StringComparison.Ordinal)
                || !ReferenceEquals(_provider?.BoardClient, context.Client)
                || _provider?.ToolOutputConnectionEpoch != context.ConnectionEpoch
                || _snapshot is not { } snapshot
                || snapshot.Progress.Value is { } current && current.Revision > card.Revision)
                return;
            _snapshot = snapshot with
            {
                Progress = new(ChatSessionDetailsReadState.Available, card),
            };
            changed = true;
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    private bool SetProgressActionState(
        ProgressActionContext context,
        ChatSessionDetailsProgressActionState state,
        bool clearRefreshKey = false)
    {
        lock (_gate)
        {
            if (_disposed || !string.Equals(_identity, context.Identity, StringComparison.Ordinal)
                || !ReferenceEquals(_provider?.BoardClient, context.Client)
                || _provider?.ToolOutputConnectionEpoch != context.ConnectionEpoch
                || _snapshot is null)
                return false;
            if (clearRefreshKey && string.Equals(_progressRefreshScope, context.RefreshScope, StringComparison.Ordinal)
                && string.Equals(_progressRefreshKey, context.IdempotencyKey, StringComparison.Ordinal))
                _progressRefreshKey = null;
            _snapshot = _snapshot with { ProgressActionState = state };
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void InvalidateProgressIfVisible(IBoardGatewayClient client)
    {
        lock (_gate)
        {
            if (!_visible || !ReferenceEquals(_eventBoardClient, client))
                return;
        }
        InvalidateProgress(client);
    }

    private sealed record ProgressActionContext(
        IBoardGatewayClient Client,
        long ConnectionEpoch,
        string Identity,
        ProgressCardTarget Target,
        string RefreshScope,
        string? IdempotencyKey = null,
        int? ExpectedRevision = null);

    /// <summary>Whether a section can be read again: failed or unavailable reads.</summary>
    internal static bool CanRetry(ChatSessionDetailsReadState state) =>
        state is ChatSessionDetailsReadState.Unavailable or ChatSessionDetailsReadState.Failed;

    internal void Retry(DetailsSection section) =>
        InvalidateSection(
            section,
            snapshot => CanRetry(State(snapshot, section)) ? MarkSectionLoading(snapshot, section) : null,
            () => _eventOperatorClient is not null && _sourceCurrent?.Invoke() == true);

    private static ChatSessionDetailsReadState State(ChatSessionDetailsSnapshot snapshot, DetailsSection section) =>
        section switch
        {
            DetailsSection.People => snapshot.People.State,
            DetailsSection.Children => snapshot.Children.State,
            DetailsSection.Diff => snapshot.Diff.State,
            DetailsSection.Processes => snapshot.Processes.State,
            DetailsSection.Outputs => snapshot.Outputs.State,
            DetailsSection.Progress => snapshot.Progress.State,
            _ => snapshot.Automations.State,
        };

    private void InvalidateProgress(IBoardGatewayClient client) =>
        InvalidateSection(DetailsSection.Progress,
            () => ReferenceEquals(_eventBoardClient, client));

    private void InvalidateSection(
        DetailsSection section,
        Func<bool> sourceIsCurrent)
        => InvalidateSections([section], sourceIsCurrent);

    private void InvalidateSection(
        DetailsSection section,
        Func<ChatSessionDetailsSnapshot, ChatSessionDetailsSnapshot?> update,
        Func<bool> sourceIsCurrent)
        => InvalidateSections([section], sourceIsCurrent, (_, snapshot) => update(snapshot));

    private ChatSessionDetailsSnapshot MarkAllLoading(ChatSessionDetailsSnapshot snapshot)
    {
        foreach (var section in Enum.GetValues<DetailsSection>())
        {
            var updated = MarkSectionLoading(snapshot, section);
            if (ReferenceEquals(updated, snapshot))
                continue;
            _sectionGenerations[(int)section]++;
            snapshot = updated;
        }
        return snapshot;
    }

    private static ChatSessionDetailsSnapshot MarkSectionLoading(
        ChatSessionDetailsSnapshot snapshot, DetailsSection section) => section switch
    {
        DetailsSection.People when snapshot.People.State != ChatSessionDetailsReadState.Unsupported =>
            snapshot with { People = new(ChatSessionDetailsReadState.Loading, snapshot.People.Value) },
        DetailsSection.Children when snapshot.Children.State != ChatSessionDetailsReadState.Unsupported =>
            snapshot with { Children = new(ChatSessionDetailsReadState.Loading, snapshot.Children.Value) },
        DetailsSection.Diff when snapshot.Diff.State != ChatSessionDetailsReadState.Unsupported =>
            snapshot with { Diff = new(ChatSessionDetailsReadState.Loading, snapshot.Diff.Value) },
        DetailsSection.Processes when snapshot.Processes.State != ChatSessionDetailsReadState.Unsupported =>
            snapshot with { Processes = new(ChatSessionDetailsReadState.Loading, snapshot.Processes.Value) },
        DetailsSection.Outputs when snapshot.Outputs.State != ChatSessionDetailsReadState.Unsupported =>
            snapshot with { Outputs = new(ChatSessionDetailsReadState.Loading, snapshot.Outputs.Value) },
        DetailsSection.Progress when snapshot.Progress.State != ChatSessionDetailsReadState.Unsupported =>
            snapshot with { Progress = new(ChatSessionDetailsReadState.Loading, snapshot.Progress.Value) },
        DetailsSection.Automations when snapshot.Automations.State != ChatSessionDetailsReadState.Unsupported =>
            snapshot with { Automations = new(ChatSessionDetailsReadState.Loading, snapshot.Automations.Value) },
        _ => snapshot,
    };

    private void InvalidateSections(
        DetailsSection[] sections,
        Func<bool>? sourceIsCurrent = null,
        Func<DetailsSection, ChatSessionDetailsSnapshot, ChatSessionDetailsSnapshot?>? update = null)
    {
        string? identity = null;
        var start = false;
        var changed = false;
        lock (_gate)
        {
            if (_disposed || !_visible || sourceIsCurrent?.Invoke() == false || _snapshot is null)
                return;
            if (_activeRead is not null)
            {
                foreach (var section in sections.Distinct())
                {
                    var updated = update is null
                        ? MarkSectionLoading(_snapshot, section)
                        : update(section, _snapshot);
                    if (updated is not null && !ReferenceEquals(updated, _snapshot))
                        _deferredInvalidations.Add(section);
                }
                if (_deferredInvalidations.Count > 0)
                    _restartAfterRead = true;
                return;
            }
            foreach (var section in sections.Distinct())
            {
                var updated = update is null
                    ? MarkSectionLoading(_snapshot, section)
                    : update(section, _snapshot);
                if (updated is null || ReferenceEquals(updated, _snapshot))
                    continue;
                _snapshot = updated;
                _sectionGenerations[(int)section]++;
                changed = true;
            }
            if (!changed)
                return;
            identity = _identity;
            start = identity is not null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        if (start && identity is not null)
            StartPending(identity);
    }

    private void ScheduleInvalidations(object source, DetailsSection[] sections)
    {
        CancellationTokenSource debounce;
        string? identity;
        lock (_gate)
        {
            if (_disposed || !_visible
                || !ReferenceEquals(_eventOperatorClient, source) && !ReferenceEquals(_eventBoardClient, source))
                return;
            identity = _identity;
            _pendingInvalidations.UnionWith(sections);
            if (_invalidationDebounce is not null)
                return;
            debounce = new CancellationTokenSource();
            _invalidationDebounce = debounce;
        }
        _ = FlushInvalidationsAsync(source, identity, debounce);
    }

    private async Task FlushInvalidationsAsync(object source, string? identity, CancellationTokenSource debounce)
    {
        try
        {
            await Task.Delay(EventRefreshDebounce, debounce.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (debounce.IsCancellationRequested)
        {
            debounce.Dispose();
            return;
        }

        DetailsSection[] sections;
        lock (_gate)
        {
            if (_disposed || !_visible || !string.Equals(_identity, identity, StringComparison.Ordinal)
                || !ReferenceEquals(_invalidationDebounce, debounce)
                || !ReferenceEquals(_eventOperatorClient, source) && !ReferenceEquals(_eventBoardClient, source))
            {
                if (ReferenceEquals(_invalidationDebounce, debounce))
                {
                    _invalidationDebounce = null;
                    _pendingInvalidations.Clear();
                }
                debounce.Dispose();
                return;
            }
            sections = _pendingInvalidations.ToArray();
            _pendingInvalidations.Clear();
            _invalidationDebounce = null;
        }
        debounce.Dispose();
        InvalidateSections(sections,
            () => ReferenceEquals(_eventOperatorClient, source) || ReferenceEquals(_eventBoardClient, source));
    }

    /// <summary>
    /// Re-reads Processes one interval after each settled read, because process events are droppable.
    /// Like the web, a denial or missing method stops polling until another read is requested.
    /// </summary>
    private void ScheduleProcessRefresh(string identity, ChatSessionDetailsReadState state)
        => ScheduleProcessRefresh(identity, state, static () => true);

    private void ScheduleProcessRefresh(
        string identity,
        ChatSessionDetailsReadState state,
        int generation,
        Func<bool> sourceCurrent)
        => ScheduleProcessRefresh(identity, state,
            () => _sectionGenerations[(int)DetailsSection.Processes] == generation && sourceCurrent());

    private void ScheduleProcessRefresh(
        string identity,
        ChatSessionDetailsReadState state,
        Func<bool> sourceCurrent)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? refresh = null;
        lock (_gate)
        {
            if (_disposed || !_visible || !string.Equals(_identity, identity, StringComparison.Ordinal)
                || !sourceCurrent())
                return;
            previous = _processRefresh;
            if (state is not (ChatSessionDetailsReadState.Denied or ChatSessionDetailsReadState.Unsupported))
                refresh = new CancellationTokenSource();
            _processRefresh = refresh;
        }
        Cancel(previous);
        if (refresh is not null)
            _ = RefreshProcessesAfterAsync(refresh);
    }

    private async Task RefreshProcessesAfterAsync(CancellationTokenSource refresh)
    {
        try
        {
            await Task.Delay(_processRefreshInterval, refresh.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested)
        {
            refresh.Dispose();
            return;
        }

        // Hiding, rebinding, disposal and newer results replace the timer. The ownership check runs
        // under the same lock as the invalidation, so a replaced timer cannot start a read.
        InvalidateSections([DetailsSection.Processes],
            () => ReferenceEquals(_processRefresh, refresh)
                && _eventOperatorClient is not null && _sourceCurrent?.Invoke() == true);
        lock (_gate)
        {
            if (ReferenceEquals(_processRefresh, refresh))
                _processRefresh = null;
        }
        refresh.Dispose();
    }

    private OpenClawChatDataProvider? _provider;
    private ChatThread? _thread;
    private string? _sessionId;
    private Func<bool>? _sourceCurrent;

    private static bool HasUnsettled(ChatSessionDetailsSnapshot snapshot) =>
        snapshot.People.State == ChatSessionDetailsReadState.Loading
        || snapshot.Children.State == ChatSessionDetailsReadState.Loading
        || snapshot.Diff.State == ChatSessionDetailsReadState.Loading
        || snapshot.Processes.State == ChatSessionDetailsReadState.Loading
        || snapshot.Outputs.State == ChatSessionDetailsReadState.Loading
        || snapshot.Progress.State == ChatSessionDetailsReadState.Loading
        || snapshot.Automations.State == ChatSessionDetailsReadState.Loading;

    private static ChatSessionDetailsSnapshot MarkLoadingUnavailable(ChatSessionDetailsSnapshot snapshot) => snapshot with
    {
        People = UnavailableIfLoading(snapshot.People),
        Children = UnavailableIfLoading(snapshot.Children),
        Diff = UnavailableIfLoading(snapshot.Diff),
        Processes = UnavailableIfLoading(snapshot.Processes),
        Outputs = UnavailableIfLoading(snapshot.Outputs),
        Progress = UnavailableIfLoading(snapshot.Progress),
        Automations = UnavailableIfLoading(snapshot.Automations),
    };

    private static ChatSessionDetailsSection<T> UnavailableIfLoading<T>(ChatSessionDetailsSection<T> section)
        where T : class => section.State == ChatSessionDetailsReadState.Loading
            ? new(ChatSessionDetailsReadState.Unavailable, section.Value)
            : section;

    private static ChatSessionDetailsSection<T> Unsupported<T>() where T : class =>
        new(ChatSessionDetailsReadState.Unsupported);

    /// <summary>
    /// Maps a failed read to its section state. Missing scopes arrive as FORBIDDEN with a detail
    /// code; lost participation arrives as a detail code under another top-level code.
    /// </summary>
    internal static ChatSessionDetailsSection<T> Failure<T>(Exception exception) where T : class
    {
        if (exception is NotSupportedException || GatewayRequestErrors.Code(exception) == "METHOD_NOT_FOUND")
            return Unsupported<T>();
        if (GatewayRequestErrors.Code(exception) is "FORBIDDEN" or "UNAUTHORIZED"
            || GatewayRequestErrors.DetailCode(exception) == GatewayRequestErrors.SessionParticipationRequired)
            return new(ChatSessionDetailsReadState.Denied);
        if (exception is OperationCanceledException or TimeoutException
            || GatewayRequestErrors.Code(exception) is "UNAVAILABLE" or "NOT_PAIRED" or "NOT_LINKED")
            return new(ChatSessionDetailsReadState.Unavailable);
        return new(ChatSessionDetailsReadState.Failed);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadText(JsonElement element, string property) =>
        ReadString(element, property) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool? ReadBool(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static int? ReadInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    private static long? ReadLong(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;

    private static void Cancel(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        CancellationTokenSource? cancel;
        CancellationTokenSource? cancelDebounce;
        CancellationTokenSource? cancelRefresh;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _visible = false;
            _restartAfterRead = false;
            cancel = _activeRead;
            _activeRead = null;
            cancelDebounce = _invalidationDebounce;
            _invalidationDebounce = null;
            cancelRefresh = _processRefresh;
            _processRefresh = null;
            _pendingInvalidations.Clear();
            _snapshot = null;
            _identity = null;
            _provider = null;
            _thread = null;
            _sessionId = null;
            _sourceCurrent = null;
        }
        BindEventSources(null, null);
        Cancel(cancelDebounce);
        Cancel(cancelRefresh);
        Cancel(cancel);
    }
}
