using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Sessions;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using OpenClawTray.Windows;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static Microsoft.UI.Reactor.Factories;
using Windows.Foundation;

namespace OpenClawTray.Chat;

internal sealed class ChatDisclosureCloseTimerSet
{
    private readonly Dictionary<string, IDisposable> _timers = new(StringComparer.Ordinal);

    internal void Schedule(string key, TimeSpan delay, Action action)
    {
        Cancel(key);
        IDisposable? timer = null;
        timer = DispatcherQueue.GetForCurrentThread().Schedule(delay, () =>
        {
            if (timer is null || !_timers.TryGetValue(key, out var current) || !ReferenceEquals(current, timer))
                return;
            _timers.Remove(key);
            action();
        });
        _timers[key] = timer;
    }

    internal void Cancel(string key)
    {
        if (_timers.Remove(key, out var timer))
            timer.Dispose();
    }

    internal void CancelAll()
    {
        foreach (var timer in _timers.Values)
            timer.Dispose();
        _timers.Clear();
    }
}

/// <summary>
/// Mounts the native Reactor chat tree into the existing XAML chat target.
/// </summary>
public static class ReactorChatHostExtensions
{
    public static Action<Action> AsPost(this DispatcherQueue dispatcher) =>
        action =>
        {
            if (!dispatcher.TryEnqueue(() => action()))
                System.Diagnostics.Debug.WriteLine("Dropped chat UI update because DispatcherQueue rejected the work item.");
        };

    /// <summary>Runs <paramref name="action"/> once after <paramref name="delay"/>; dispose to cancel.</summary>
    internal static IDisposable Schedule(this DispatcherQueue dispatcher, TimeSpan delay, Action action)
    {
        var timer = dispatcher.CreateTimer();
        timer.Interval = delay;
        timer.IsRepeating = false;
        return new TimerLease(timer, action);
    }

    private sealed class TimerLease : IDisposable
    {
        private readonly DispatcherQueueTimer _timer;
        private readonly TypedEventHandler<DispatcherQueueTimer, object> _tick;
        private bool _disposed;

        internal TimerLease(DispatcherQueueTimer timer, Action action)
        {
            _timer = timer;
            _tick = (_, _) =>
            {
                Dispose();
                action();
            };
            timer.Tick += _tick;
            timer.Start();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= _tick;
        }
    }

    /// <summary>Builds the reset-confirmation dialog closure and creates one
    /// <see cref="ChatComposerSession"/> from the
    /// resolved <paramref name="composerFactory"/>. Callers pass the returned session
    /// into <see cref="MountReactorChat"/>. <see cref="IChatComposerFactory"/> and
    /// <see cref="ChatComposerHostActions"/> stay internal — this helper, not a
    /// public factory parameter on <c>MountReactorChat</c>, is their only call site
    /// outside this file.</summary>
    internal static ChatComposerSession CreateComposerSession(
        Border target,
        IChatComposerFactory composerFactory,
        IChatDataProvider provider,
        Func<CancellationToken, Action?, Task<string?>>? onVoiceRequest,
        Action<Action<IReadOnlyList<ChatAttachment>>>? onAttachClick,
        Action<bool>? onSpeakerMuteChanged,
        bool initialMuted,
        Action onSandboxSettingsClick,
        Action? onSessionNavigationStarting = null,
        Action<string, string?>? onSessionSelected = null,
        Action<string>? onSpeechTargetChanged = null,
        Func<IDisposable>? beginModal = null,
        Action<string>? onSessionCreated = null,
        Action<string, string>? onSessionPromoted = null,
        Action? onComposerChanged = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(composerFactory);
        ArgumentNullException.ThrowIfNull(provider);

        async Task<bool> ConfirmResetAsync(string sessionKey, string? displayName)
        {
            if (target.XamlRoot is null)
                return false;

            var prompt = SessionActionPlanner.BuildPrompt(
                SessionActionKind.Reset,
                sessionKey,
                displayName,
                SessionActionPlanner.IsMainSessionKeyShape(sessionKey));
            if (prompt is null)
                return true;

            var localized = SessionActionPromptLocalizer.Localize(prompt);
            var dialog = new ContentDialog
            {
                Title = localized.Title,
                Content = localized.Body,
                PrimaryButtonText = localized.ConfirmLabel,
                CloseButtonText = LocalizationHelper.GetString("SessionActionPrompt_CancelLabel"),
                DefaultButton = ContentDialogButton.None,
                XamlRoot = target.XamlRoot,
            };
            dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
            using var modal = beginModal?.Invoke();
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        var hostActions = new ChatComposerHostActions(
            ConfirmResetAsync,
            onAttachClick,
            onVoiceRequest,
            onSpeakerMuteChanged,
            onSessionNavigationStarting,
            onSessionSelected,
            SandboxSettingsNavigation: onSandboxSettingsClick,
            SpeechTargetChanged: onSpeechTargetChanged,
            SessionCreated: onSessionCreated,
            SessionPromoted: onSessionPromoted,
            ComposerChanged: onComposerChanged,
            SystemToolsSettingsNavigation: async () =>
            {
                var app = (App)Application.Current;
                if (!await ((IAppCommands)app).TryNavigateAsync("permissions") ||
                    app.ActiveHubWindow is not WorkspaceWindow { IsSettingsVisible: true, SettingsView: { } settings })
                    throw new InvalidOperationException(LocalizationHelper.GetString("SharedFolders_SettingsUnavailable"));
                settings.RevealSearchTarget(new(HubSearchTargetKind.Page, "permissions", "SystemRun"));
            },
            FolderPickerRequest: async () =>
            {
                if (target.XamlRoot?.ContentIslandEnvironment.AppWindowId is not { } windowId)
                    throw new InvalidOperationException("The chat window is not available for folder selection.");
                var picker = new global::Windows.Storage.Pickers.FolderPicker
                {
                    SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, Microsoft.UI.Win32Interop.GetWindowFromWindowId(windowId));
                using var modal = beginModal?.Invoke();
                return (await picker.PickSingleFolderAsync())?.Path;
            },
            ConfirmFolderAccessRemovalAsync: async path =>
            {
                if (target.XamlRoot is null)
                    throw new InvalidOperationException("The chat window is not available for folder access confirmation.");
                var dialog = new ContentDialog
                {
                    Title = LocalizationHelper.GetString("SharedFolders_RemoveTitle"),
                    Content = new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                            new TextBlock { Text = LocalizationHelper.GetString("SharedFolders_RemoveBody"), TextWrapping = TextWrapping.Wrap },
                            new TextBlock { Text = LocalizationHelper.GetString("SharedFolders_RemoveLimitations"), TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                        },
                    },
                    PrimaryButtonText = LocalizationHelper.GetString("SharedFolders_RemoveConfirm"),
                    CloseButtonText = LocalizationHelper.GetString("SessionActionPrompt_CancelLabel"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = target.XamlRoot,
                };
                using var modal = beginModal?.Invoke();
                return await dialog.ShowAsync() == ContentDialogResult.Primary;
            });
        return composerFactory.Create(provider, hostActions, initialMuted);
    }

    /// <summary>Transfers ownership of the session, including disposal if mounting fails.</summary>
    internal static MountedReactorChat MountReactorChat(
        this Window window,
        Border target,
        IChatDataProvider provider,
        ChatComposerSession composerSession,
        string? initialThreadId = null,
        Func<string, Task>? onReadAloud = null,
        Action? onStopSpeaking = null,
        bool initialThreadIsExplicitSelection = true,
        IChatAgentRosterSource? agentRosterSource = null,
        string userDisplayName = "",
        ImageSource? userProfilePicture = null,
        ChatDashboardBinding? dashboards = null,
        bool compact = false,
        bool askOpenClawAvailable = false,
        Func<OpenClawReactorChatRootProps, OpenClawReactorChatRootProps>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(composerSession);
        MountedReactorChat? mounted = null;
        try
        {
            ArgumentNullException.ThrowIfNull(window);
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(provider);

            // External ingress is bound once per session, not on every render.
            var callbacks = new ReactorChatHostCallbacks
            {
                AttachFiles = attachments => composerSession.Controller.AddAttachments(attachments),
                SetVoiceTranscript = text => composerSession.ViewModel.SetVoiceTranscript(text),
                SetVoiceAudioLevel = level => composerSession.ViewModel.SetVoiceAudioLevel(level),
                TriggerVoiceRecording = () => composerSession.Controller.StartVoiceRecording(),
                SetSpeakerMuted = muted => composerSession.ViewModel.SetSpeakerMuted(muted),
            };

            var props = new OpenClawReactorChatRootProps(
                provider,
                composerSession,
                initialThreadId,
                onReadAloud,
                onStopSpeaking,
                InitialThreadIsExplicitSelection: initialThreadIsExplicitSelection,
                AgentRosterSource: agentRosterSource,
                UserDisplayName: userDisplayName,
                UserProfilePicture: userProfilePicture,
                Compact: compact)
            {
                Dashboards = dashboards,
                AskOpenClawAvailable = askOpenClawAvailable,
            };
            if (configure is not null)
                props = configure(props);
            var host = new ReactorHostControl();
            mounted = new MountedReactorChat(target, host, callbacks, props);
            host.Mount(_ => Component<OpenClawReactorChatRoot, OpenClawReactorChatRootProps>(props));
            target.Child = host;
            VisualTestCapture.ScheduleSignalCapture(target);
            return mounted;
        }
        catch
        {
            if (mounted is not null)
                mounted.Dispose();
            else
                composerSession.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Imperative host handle used by the Workspace chat page for attachment
/// and voice input that originates outside the declarative chat tree. Owns the one
/// <see cref="ChatComposerSession"/> created for this mount and disposes it exactly
/// once, alongside the Reactor host.
/// </summary>
public sealed class MountedReactorChat(
    Border target,
    ReactorHostControl host,
    ReactorChatHostCallbacks callbacks,
    OpenClawReactorChatRootProps props) : IDisposable
{
    private readonly ChatComposerSession session = props.ComposerSession;
    private int _disposed;

    internal void ApplyUserIdentity(string displayName, ImageSource? profilePicture)
    {
        if (_disposed != 0 ||
            (props.UserDisplayName == displayName && ReferenceEquals(props.UserProfilePicture, profilePicture)))
            return;

        props = props with { UserDisplayName = displayName, UserProfilePicture = profilePicture };
        // Mount reconciles the same root component, retaining its selected thread, composer and queue.
        host.Mount(_ => Component<OpenClawReactorChatRoot, OpenClawReactorChatRootProps>(props));
    }

    internal void ApplyAskOpenClawAvailable(bool available)
    {
        if (_disposed != 0 || props.AskOpenClawAvailable == available)
            return;

        props = props with { AskOpenClawAvailable = available };
        host.Mount(_ => Component<OpenClawReactorChatRoot, OpenClawReactorChatRootProps>(props));
    }

    internal ChatThread? CurrentThread => session.ViewModel.Inputs?.CurrentThread;
    internal string? CurrentThreadId => CurrentThread?.Id;
    internal bool HasUnsentComposerContent => session.Controller.HasUnsentComposerContent;

    internal ChatConversationPanelState ConversationPanels => props.Panels;

    internal bool TrySelectSession(string sessionKey) => session.Controller.TrySelectSession(sessionKey);

    internal void DiscardConversationDraft(string sessionKey) =>
        session.Controller.DiscardConversationDraft(sessionKey);

    internal void RegisterDraft(ChatDraft draft) => session.Controller.RegisterDraft(draft);

    internal void MarkCreatedSession(string sessionKey) => session.Placement?.MarkCreatedSession(sessionKey);

    internal void InvalidatePendingSessionNavigation() => session.Controller.InvalidatePendingSessionNavigation();

    internal void CancelVoiceRecording() => session.Controller.CancelVoiceRecording();

    internal void SetHostVisible(bool visible) => session.SetHostVisible(visible);

    internal void FocusInput() => session.RequestInputFocus();

    /// <summary>
    /// Best-effort composer prefill: never replaces text or attachments the user already has, never sends,
    /// and never moves focus. Returns false when nothing was written.
    /// </summary>
    internal bool TryPrefillDraft(string text)
    {
        if (_disposed != 0 || string.IsNullOrWhiteSpace(text) ||
            session.ViewModel.Draft.Length != 0 || session.ViewModel.PendingAttachments.Count != 0)
            return false;
        session.ViewModel.SetDraft(text);
        return true;
    }

    internal void ClearComposerDraft()
    {
        if (_disposed == 0)
            session.ViewModel.SetDraft(string.Empty);
    }

    public void AttachFiles(IReadOnlyList<ChatAttachment> attachments) =>
        callbacks.AttachFiles?.Invoke(attachments);

    public void SetVoiceTranscript(string? text) =>
        callbacks.SetVoiceTranscript?.Invoke(text);

    public void SetVoiceAudioLevel(float level) =>
        callbacks.SetVoiceAudioLevel?.Invoke(level);

    public void TriggerVoiceRecording() =>
        callbacks.TriggerVoiceRecording?.Invoke();

    public bool HasVoiceTrigger => callbacks.TriggerVoiceRecording is not null;

    public void SetSpeakerMuted(bool muted) =>
        callbacks.SetSpeakerMuted?.Invoke(muted);

    /// <summary>First-wins/idempotent: only the first call performs teardown
    /// (session disposal, callback clearing, host disposal, target detach); every
    /// later call — concurrent or sequential — is a no-op. This matters because
    /// <see cref="ReactorHostControl.Dispose"/> is not itself guaranteed idempotent,
    /// so a repeated external <c>Dispose()</c> call must never reach it twice.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        session.Dispose();
        callbacks.Clear();
        host.Dispose();
        if (ReferenceEquals(target.Child, host))
            target.Child = null;
    }
}

public sealed class ReactorChatHostCallbacks
{
    public Action<IReadOnlyList<ChatAttachment>>? AttachFiles { get; set; }
    public Action<string?>? SetVoiceTranscript { get; set; }
    public Action<float>? SetVoiceAudioLevel { get; set; }
    public Action? TriggerVoiceRecording { get; set; }
    public Action<bool>? SetSpeakerMuted { get; set; }

    public void Clear()
    {
        AttachFiles = null;
        SetVoiceTranscript = null;
        SetVoiceAudioLevel = null;
        TriggerVoiceRecording = null;
        SetSpeakerMuted = null;
    }
}
