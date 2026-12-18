using System;
using System.Threading;
using OpenClaw.Shared;
using OpenClawTray.Presentation;

namespace OpenClawTray.Chat;

/// <summary>
/// One transient host-mount bundle: a <see cref="ChatComposerViewModel"/>, a
/// <see cref="ChatComposerController"/>, and their shared
/// <see cref="ChatComposerHostActions"/>. Created by the stateless
/// <see cref="IChatComposerFactory"/> and owned/disposed exactly once by
/// <see cref="MountedReactorChat"/>. Draft, attachment, focus, popup and voice state
/// stay mount-local while provider/runtime state survives the Workspace window.
/// Public only because it is a property type on the pre-existing public
/// <see cref="OpenClawReactorChatRootProps"/> and a constructor parameter of the
/// pre-existing public <see cref="MountedReactorChat"/>; every other member (and the
/// constructor itself) stays internal — only <see cref="Dispose"/> is a public
/// <see cref="IDisposable"/> member the pre-existing host API needs to call.
/// </summary>
public sealed class ChatComposerSession : IDisposable
{
    private int _disposed;
    private long _inputRevision;
    private bool _hostVisible = true;
    private bool _composerVisible = true;
    private bool _conversationVisible = true;
    internal event Action? InputFocusRequested;
    internal bool IsInputFocusPending { get; private set; }
    private readonly ISettingsStore _settingsStore;
    private readonly SandboxStatusStore _sandboxStatus;

    internal ChatComposerSession(
        ChatComposerViewModel viewModel,
        ChatComposerController controller,
        ChatComposerHostActions hostActions,
        ISettingsStore settingsStore,
        SandboxStatusStore sandboxStatus,
        ChatPlacementController? placement = null)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Controller = controller ?? throw new ArgumentNullException(nameof(controller));
        HostActions = hostActions ?? throw new ArgumentNullException(nameof(hostActions));
        Placement = placement;
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _sandboxStatus = sandboxStatus ?? throw new ArgumentNullException(nameof(sandboxStatus));
        _settingsStore.Changed += OnSettingsChanged;
        _sandboxStatus.Changed += OnSandboxStatusChanged;
        if (Placement is not null)
            Placement.Changed += OnPlacementChanged;
        ViewModel.ApplySandboxSettings(_settingsStore.Current);
        ViewModel.ApplySandboxStatus(_sandboxStatus.Current);
    }

    internal ChatComposerViewModel ViewModel { get; }

    internal ChatComposerController Controller { get; }

    internal ChatComposerHostActions HostActions { get; }
    internal ChatPlacementController? Placement { get; }

    /// <summary>
    /// The conversation this composer shows, or null before the first projection and while it targets
    /// a new-chat draft the Gateway has not created (the web UI does not declare an uncreated chat). A draft
    /// the Gateway has created is its session, before and after its first message is accepted. A projection
    /// reports a change with <see cref="ChatComposerHostActions.ViewedChatChanged"/>; a send that creates the
    /// shown draft's session without new inputs reports it with
    /// <see cref="ChatComposerHostActions.DeclarationChanged"/>.
    /// </summary>
    internal ViewedChat? ViewedChat { get; private set; }

    /// <summary>
    /// The new-chat draft this composer shows while the Gateway has not created it, with the agent and the
    /// picked model it would start (<c>sessions.newChat.shown</c>); null for a created conversation and for a
    /// draft placed on another machine, whose model the Gateway host would not run (the web UI's rule). A draft
    /// that leaves its agent to the Gateway names none here: <see cref="ChatNewChatSignal"/> reports the
    /// default agent of the connection it reports on.
    /// </summary>
    internal ShownNewChat? NewChat { get; private set; }

    /// <summary>
    /// True while the last projection shows a conversation its provider lists, or a new-chat draft of this composer;
    /// false before the first projection and for a session the provider does not list (a pending selection, or the
    /// compose target before its first message). After a switch to another saved Gateway the chat page declares
    /// nothing until this is true, so a chat carried over from the previous Gateway is never declared to the new one.
    /// </summary>
    internal bool ShowsListedChat { get; private set; }

    private ChatComposerInputs? _lastInputs;
    private bool _applyingInputs;

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs args) =>
        ViewModel.ApplySandboxSettings(args.Snapshot);

    // A location change does not re-project the composer inputs. It can move the draft off this Gateway, and a
    // send can create the shown draft's Gateway session without new inputs (after a refused first message only
    // the composer re-renders). Neither renders another conversation, so the host re-syncs without ending a
    // navigation request. A change raised while ApplyInputs runs is left to that projection.
    private void OnPlacementChanged()
    {
        if (Volatile.Read(ref _disposed) != 0 || _applyingInputs || _lastInputs is not { } inputs) return;
        var viewedChanged = UpdateViewedChat(inputs);
        if (UpdateNewChat(inputs) || viewedChanged)
            HostActions.DeclarationChanged?.Invoke();
    }

    // A draft is the session the Gateway created for it, also while a placement on another machine is dispatched
    // and once its first message was accepted (the Gateway knows no draft key), and nothing before that.
    private bool UpdateViewedChat(ChatComposerInputs inputs)
    {
        var viewed = inputs.PlacementDraft is { } draft
            ? draft.ViewedSessionKey is { Length: > 0 } created
                ? new ViewedChat(created, inputs.CurrentThread.AgentId)
                : null
            : new ViewedChat(inputs.CurrentThread.Id, inputs.CurrentThread.AgentId);
        if (viewed == ViewedChat) return false;
        ViewedChat = viewed;
        return true;
    }

    // A draft the Gateway has not created that would run on this Gateway. A Gateway-default draft projects the
    // displayed thread's agent, not the one the Gateway will pick, so its target names no agent.
    private bool UpdateNewChat(ChatComposerInputs inputs)
    {
        var newChat = inputs.PlacementDraft is { IsCompleted: false, ViewedSessionKey: null } draft &&
            draft.PlacementSelection?.Environment.IsLocal != false &&
            (draft.UsesGatewayDefaultAgent
                ? NewChatTarget.ForGatewayDefaultAgent(inputs.CurrentThread.Model)
                : NewChatTarget.Create(inputs.CurrentThread.AgentId, inputs.CurrentThread.Model)) is { } target
                ? new ShownNewChat(draft.Key, target)
                : null;
        if (newChat == NewChat) return false;
        NewChat = newChat;
        return true;
    }

    private void OnSandboxStatusChanged(object? sender, SandboxStatusSnapshot snapshot) =>
        ViewModel.ApplySandboxStatus(snapshot);

    /// <summary>Applies the latest committed immutable projection with a
    /// session-monotonic revision that survives composer view remounts.</summary>
    internal void ApplyInputs(ChatComposerInputs inputs)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _lastInputs = inputs;
        var previousInputs = ViewModel.Inputs;
        var previousThread = previousInputs?.CurrentThread.Id;
        _composerVisible = inputs.IsVisible;
        ApplyVisibility();
        ViewModel.ApplyInputs(inputs with
        {
            Revision = Interlocked.Increment(ref _inputRevision),
        });
        if (!inputs.PlacementTargetIsNew &&
            (previousInputs is null || previousInputs.PlacementTargetIsNew ||
             !string.Equals(previousThread, inputs.CurrentThread.Id, StringComparison.Ordinal)))
            Controller.AdmitMaterializedSession(inputs.CurrentThread.Id);
        // Placement.ApplyInputs raises Placement.Changed inline. This projection reports the conversation it
        // renders itself below (a rendered answer ends a navigation request), so that change is no re-sync.
        _applyingInputs = true;
        try
        {
            Placement?.ApplyInputs(inputs);
        }
        finally
        {
            _applyingInputs = false;
        }
        if (!string.Equals(previousThread, inputs.CurrentThread.Id, StringComparison.Ordinal))
            HostActions.SpeechTargetChanged?.Invoke(inputs.CurrentThread.Id);
        var listed = inputs.CurrentThread.IsGatewayListed || inputs.PlacementDraft is not null;
        var listedChanged = listed != ShowsListedChat;
        ShowsListedChat = listed;
        var viewedChanged = UpdateViewedChat(inputs);
        if (viewedChanged)
            HostActions.ViewedChatChanged?.Invoke(ViewedChat);
        // The same chat can become listed (its first message created it), which renders nothing new.
        if (UpdateNewChat(inputs) || (listedChanged && !viewedChanged))
            HostActions.DeclarationChanged?.Invoke();
    }

    internal void SetHostVisible(bool visible)
    {
        _hostVisible = visible;
        ApplyVisibility();
        if (!visible)
        {
            IsInputFocusPending = false;
            ViewModel.SetVoiceTranscript(null);
            ViewModel.SetVoiceAudioLevel(0);
        }
    }

    internal void RequestInputFocus()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_hostVisible) return;
        IsInputFocusPending = true;
        InputFocusRequested?.Invoke();
    }

    internal void CompleteInputFocus() => IsInputFocusPending = false;

    internal void SetConversationVisible(bool visible)
    {
        _conversationVisible = visible;
        ApplyVisibility();
    }

    private void ApplyVisibility() =>
        Controller.SetComposerVisible(_hostVisible && _composerVisible && _conversationVisible);

    /// <summary>Disposes the controller then the view model exactly once. Safe to
    /// call multiple times; repeated calls are a no-op.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _settingsStore.Changed -= OnSettingsChanged;
        if (Placement is not null)
            Placement.Changed -= OnPlacementChanged;
        IsInputFocusPending = false;
        InputFocusRequested = null;
        _sandboxStatus.Changed -= OnSandboxStatusChanged;
        Controller.Dispose();
        Placement?.Dispose();
        ViewModel.Dispose();
    }
}
