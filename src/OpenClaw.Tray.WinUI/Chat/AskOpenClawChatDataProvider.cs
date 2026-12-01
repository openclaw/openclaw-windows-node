// Presents one AskOpenClawConversation through IChatDataProvider so the "Ask OpenClaw" Home tab renders
// on the shared chat surface (OpenClawReactorChatRoot): the same timeline bubbles, avatar, thinking row
// and composer as an agent chat. The conversation stays the only state owner. This adapter projects its
// snapshot into a single read-only thread and forwards composer sends; it adds no retry, queue or
// placement behavior. Cards (questions, wizard steps, secrets, notices) render in the root's helper
// accessory slot, and ComposerState decides when the composer gives way to them.
//
// Usage:
//   var provider = new AskOpenClawChatDataProvider(conversation,
//       kind => ReactorAskOpenClawCards.EchoText(kind),
//       () => ReactorAskOpenClawCards.L("AskOpenClaw_OutcomeUnknownLabel", "Delivery status unknown"));
//   window.MountReactorChat(host, provider, composer, initialThreadId: AskOpenClawChatDataProvider.ThreadId,
//       configure: props => props with
//       {
//           HelperComposer = () => AskOpenClawChatDataProvider.ComposerState(conversation.Snapshot(), placeholder),
//       });
//   await provider.DisposeAsync(); // unsubscribes from the conversation

using System.Collections.Immutable;
using OpenClaw.Chat;
using OpenClaw.Shared;

namespace OpenClawTray.Chat;

/// <summary>Composer visibility and connected placeholder for a helper conversation, read at each render.</summary>
internal readonly record struct ChatHelperComposerState(bool Hidden, string? Placeholder);

internal sealed class AskOpenClawChatDataProvider : IChatDataProvider
{
    internal const string ThreadId = "ask-openclaw";
    internal const string AgentId = "openclaw";
    private const string Title = "Ask OpenClaw";
    private static readonly IReadOnlySet<string> CurrentHistory = ImmutableHashSet.Create(ThreadId);

    private readonly AskOpenClawConversation _conversation;
    private readonly Func<AskOpenClawEntryKind, string> _echoText;
    private readonly Func<string> _outcomeUnknownText;
    private readonly object _publishGate = new();
    private bool _disposed;

    public AskOpenClawChatDataProvider(
        AskOpenClawConversation conversation,
        Func<AskOpenClawEntryKind, string> echoText,
        Func<string> outcomeUnknownText)
    {
        _conversation = conversation ?? throw new ArgumentNullException(nameof(conversation));
        _echoText = echoText ?? throw new ArgumentNullException(nameof(echoText));
        _outcomeUnknownText = outcomeUnknownText ?? throw new ArgumentNullException(nameof(outcomeUnknownText));
        _conversation.Changed += OnConversationChanged;
    }

    public string DisplayName => Title;

    public event EventHandler<ChatDataChangedEventArgs>? Changed;

    // The helper raises no turn-complete or permission notifications.
    public event EventHandler<ChatProviderNotificationEventArgs>? NotificationRequested
    {
        add { }
        remove { }
    }

    public Task<ChatDataSnapshot> LoadAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Project(_conversation.Snapshot(), _echoText, _outcomeUnknownText));

    /// <summary>
    /// Admits the message to the conversation. A synchronous refusal (busy, syncing, retry needed or a
    /// card awaiting an answer) is a definite rejection so the composer keeps the text. An admitted
    /// turn completes here: its row, thinking state and any failure notice come from the conversation.
    /// </summary>
    public Task SendMessageAsync(string threadId, string message, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            throw new ChatSendRejectedException("Ask OpenClaw is closed.");
        var send = _conversation.SendMessageAsync(message);
        if (send.IsFaulted || send.IsCanceled)
            return send;
        if (send.IsCompletedSuccessfully && !send.Result)
            throw new ChatSendRejectedException("Ask OpenClaw is not ready for a message.");
        _ = send.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public Task StopResponseAsync(string threadId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetThreadSuspendedAsync(string threadId, bool suspended, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task DeleteThreadAsync(string threadId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetModelAsync(string threadId, string model, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetThinkingLevelAsync(string threadId, string thinkingLevel, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetPermissionModeAsync(string threadId, bool allowAll, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task RespondToPermissionAsync(string threadId, string requestId, string action, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        lock (_publishGate)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
        }
        _conversation.Changed -= OnConversationChanged;
        return ValueTask.CompletedTask;
    }

    /// <summary>Projects the conversation into the shared chat model: one thread with plain user and assistant rows.</summary>
    internal static ChatDataSnapshot Project(
        AskOpenClawSnapshot snapshot,
        Func<AskOpenClawEntryKind, string> echoText,
        Func<string> outcomeUnknownText)
    {
        var entries = ImmutableList.CreateBuilder<ChatTimelineItem>();
        foreach (var entry in snapshot.Entries)
        {
            var (kind, text) = entry.Kind switch
            {
                AskOpenClawEntryKind.Assistant => (ChatTimelineItemKind.Assistant, entry.Text),
                AskOpenClawEntryKind.User => (ChatTimelineItemKind.User, entry.Text),
                _ => (ChatTimelineItemKind.User, echoText(entry.Kind)),
            };
            entries.Add(new ChatTimelineItem("ask-" + entry.Id, kind, text));
            if (entry.OutcomeUnknown)
                entries.Add(new ChatTimelineItem(
                    $"ask-{entry.Id}-outcome-unknown",
                    ChatTimelineItemKind.Status,
                    outcomeUnknownText(),
                    Tone: ChatTone.Warning));
        }
        var thinking = snapshot.Phase == AskOpenClawPhase.Thinking;
        var timeline = ChatTimelineState.Initial() with
        {
            Entries = entries.ToImmutable(),
            TurnActive = thinking,
            HistoryLoaded = true,
            NextId = entries.Count + 1,
        };
        var thread = new ChatThread
        {
            Id = ThreadId,
            Title = Title,
            AgentId = AgentId,
            Status = ChatThreadStatus.Running,
            Activity = thinking ? ChatActivity.Working : ChatActivity.Idle,
        };
        var connected = snapshot.Phase is not (AskOpenClawPhase.Disconnected or AskOpenClawPhase.Unavailable);
        return new ChatDataSnapshot(
            [thread],
            new Dictionary<string, ChatTimelineState> { [ThreadId] = timeline },
            ThreadId,
            connected ? "Connected" : "Disconnected",
            [],
            new ChatComposeTarget(ThreadId, connected, AgentId),
            CommandsSupported: false,
            CurrentHistoryThreads: CurrentHistory);
    }

    internal static string SensitiveInputContextKey(AskOpenClawSnapshot snapshot) =>
        snapshot.Step?.Id ?? snapshot.Question?.Id ?? string.Empty;

    internal static bool NeedsControlUi(AskOpenClawSnapshot snapshot, SystemAgentChatStep step) =>
        snapshot.StepUnsupported ||
        step.Kind == SystemAgentChatStepKind.Select && step.Options.Count == 0;

    internal static bool ShouldRestoreSensitiveInput(
        string sentSessionId,
        string sentContextKey,
        bool sent,
        AskOpenClawSnapshot current,
        string currentSessionId)
    {
        if (sent || !string.Equals(sentContextKey, SensitiveInputContextKey(current), StringComparison.Ordinal))
            return false;
        return string.Equals(sentSessionId, currentSessionId, StringComparison.Ordinal) &&
            current.Notice is AskOpenClawNotice.None or AskOpenClawNotice.NotSent;
    }

    /// <summary>
    /// The composer stays for free text: idle chat, a non-sensitive text step, or a question that also
    /// takes typed answers. Buttons, secrets and connection states take its place in the accessory.
    /// </summary>
    internal static ChatHelperComposerState ComposerState(AskOpenClawSnapshot snapshot, string defaultPlaceholder)
    {
        var textStep = snapshot.Step is { Kind: SystemAgentChatStepKind.Text, Sensitive: false } step ? step : null;
        var hidden = snapshot.Phase is not (AskOpenClawPhase.Ready or AskOpenClawPhase.Thinking)
            || snapshot.SensitiveInput
            || snapshot.Step is not null && textStep is null
            || snapshot.Question is { AllowsFreeText: false };
        var placeholder = textStep?.Placeholder is { Length: > 0 } hint ? hint : defaultPlaceholder;
        return new ChatHelperComposerState(hidden, placeholder);
    }

    /// <summary>A masked value gets its own input only where typed text is accepted; buttons answer other steps.</summary>
    internal static bool ShowsSecretInput(AskOpenClawSnapshot snapshot) =>
        snapshot.SensitiveInput && (snapshot.Step is null
            ? snapshot.Question is not { AllowsFreeText: false }
            : snapshot.Step.Kind == SystemAgentChatStepKind.Text);

    private void OnConversationChanged(object? sender, EventArgs e)
    {
        // Publishing under one lock keeps snapshots ordered when the conversation raises from several threads.
        lock (_publishGate)
        {
            if (_disposed)
                return;
            Changed?.Invoke(this, new ChatDataChangedEventArgs(
                Project(_conversation.Snapshot(), _echoText, _outcomeUnknownText)));
        }
    }
}
