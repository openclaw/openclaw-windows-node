using OpenClaw.Shared;
using OpenClaw.Shared.Capabilities;
using OpenClaw.Shared.Markdown;
using OpenClawTray.Services;

namespace OpenClawTray.Chat;

/// <summary>
/// Owns native chat provider lifecycle, chat-specific speech playback and the chat-open signals that
/// tell the Gateway which chats are on screen, including a new chat before it exists.
/// </summary>
public sealed class OpenClawChatCoordinator : IDisposable
{
    private readonly SettingsManager _settings;
    private readonly Func<NodeService?> _nodeServiceAccessor;
    private readonly Func<IDisposable?> _acquirePlaybackMute;
    private readonly Func<TtsSpeakArgs, CancellationToken, Task> _speakAsync;
    private readonly Action _stopPlayback;
    private readonly IOpenClawLogger _logger;
    private readonly Action<Action>? _post;
    private readonly object _gate = new();
    private readonly object _manualSpeechGate = new();
    private OpenClawChatDataProvider? _provider;
    private readonly ChatTaskSuggestionCustody _taskCustody = new();
    private TextToSpeechService? _fallbackTextToSpeech;
    private string? _lastManualSpeechText;
    private DateTimeOffset _lastManualSpeechAt;
    private CancellationTokenSource _speechCancellation = new();
    internal static readonly TimeSpan PlaybackMuteTail = TimeSpan.FromMilliseconds(300);
    private readonly GatewaySpeechPlayback _gatewaySpeech;
    /// <summary>Chats the user has on screen, declared to the operator connection (<c>sessions.viewers.set</c>).</summary>
    public ChatSessionViewers SessionViewers { get; }
    /// <summary>A new chat the user has on screen before it exists, reported to the operator connection (<c>sessions.newChat.shown</c>).</summary>
    public ChatNewChatSignal NewChatSignal { get; }
    private bool _gatewayVoiceEnabled;
    private bool _ttsPlaybackAllowed;
    private string? _speechTarget;
    public GatewaySpeechPlaybackState SpeechState { get; private set; } = new(GatewaySpeechPhase.Idle);
    public event Action<GatewaySpeechPlaybackState>? SpeechStateChanged;
    private bool _disposed;

    /// <summary>
    /// When true, automatic response speech is suppressed. Manual Read Aloud bypasses mute.
    /// Toggled by the speaker mute button in the chat composer.
    /// Setting to true also interrupts any currently playing speech.
    /// </summary>
    private bool _isMuted;
    public bool IsMuted
    {
        get { lock (_gate) return _isMuted; }
        set
        {
            lock (_gate)
            {
                _isMuted = value;
                if (value) StopSpeaking();
            }
            if (!value) return;
            // Speaker mute silences everything on the shared player,
            // including agent-initiated tts.speak audio.
            try { _stopPlayback(); }
            catch (Exception ex) { _logger.Debug($"OpenClawChatCoordinator: stop playback on mute failed: {ex.Message}"); }
        }
    }

    public OpenClawChatCoordinator(
        SettingsManager settings,
        Func<NodeService?> nodeServiceAccessor,
        IOpenClawLogger logger,
        Action<Action>? post,
        Func<IDisposable?> acquirePlaybackMute)
        : this(settings, nodeServiceAccessor, logger, post, acquirePlaybackMute, null, null)
    {
    }

    // The native synthesis/player boundary is replaceable without replacing
    // coordinator mute, cancellation or resolver behavior.
    internal OpenClawChatCoordinator(
        SettingsManager settings,
        Func<NodeService?> nodeServiceAccessor,
        IOpenClawLogger logger,
        Action<Action>? post,
        Func<IDisposable?> acquirePlaybackMute,
        Func<TtsSpeakArgs, CancellationToken, Task>? speakAsync,
        Action? stopPlayback)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _nodeServiceAccessor = nodeServiceAccessor ?? throw new ArgumentNullException(nameof(nodeServiceAccessor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _post = post;
        _acquirePlaybackMute = acquirePlaybackMute ?? throw new ArgumentNullException(nameof(acquirePlaybackMute));
        _speakAsync = speakAsync ?? (async (args, token) =>
        {
            var tts = _nodeServiceAccessor()?.TextToSpeech ?? GetFallbackTextToSpeechService();
            await tts.SpeakAsync(args, token).ConfigureAwait(false);
        });
        _stopPlayback = stopPlayback ?? (() =>
            (_nodeServiceAccessor()?.TextToSpeech ?? _fallbackTextToSpeech)?.StopSpeaking());
        _gatewayVoiceEnabled = settings.UseGatewayVoice;
        _ttsPlaybackAllowed = SpeechSetupReadiness.IsChatTtsPlaybackReady(settings);
        _gatewaySpeech = new(() => SpeechSetupReadiness.IsChatTtsPlaybackReady(_settings));
        _gatewaySpeech.Changed += PublishSpeechState;
        SessionViewers = new ChatSessionViewers(logger, post);
        NewChatSignal = new ChatNewChatSignal(logger, post);
        settings.Saved += OnSettingsSaved;
    }

    private void OnSettingsSaved(object? sender, EventArgs e)
    {
        var playbackAllowed = SpeechSetupReadiness.IsChatTtsPlaybackReady(_settings);
        var retire = _gatewayVoiceEnabled != _settings.UseGatewayVoice
            || (_ttsPlaybackAllowed && !playbackAllowed);
        _gatewayVoiceEnabled = _settings.UseGatewayVoice;
        _ttsPlaybackAllowed = playbackAllowed;
        if (retire) StopSpeaking();
    }

    private void PublishSpeechState(GatewaySpeechPlaybackState state)
    {
        lock (_gate)
        {
            if (_disposed) return;
            SpeechState = state;
        }
        void Notify()
        {
            if (!_disposed && ReferenceEquals(SpeechState, state)) SpeechStateChanged?.Invoke(state);
        }
        if (_post is { } post) post(Notify); else Notify();
    }

    public void SetSpeechTarget(string? target)
    {
        _gatewaySpeech.SetTarget(target);
        if (string.Equals(_speechTarget, target, StringComparison.Ordinal)) return;
        _speechTarget = target;
        PublishSpeechState(new(GatewaySpeechPhase.Idle));
    }

    public OpenClawChatDataProvider? Provider
    {
        get
        {
            lock (_gate)
            {
                return _provider;
            }
        }
    }

    public void SetOperatorClient(OpenClawGatewayClient? client, string? gatewayRecordId = null)
    {
        OpenClawChatDataProvider? oldProvider;
        _gatewaySpeech.SetClient(client);
        SessionViewers.SetClient(client);
        NewChatSignal.SetClient(client);
        PublishSpeechState(new(GatewaySpeechPhase.Idle));

        lock (_gate)
        {
            if (_disposed) return;
            oldProvider = _provider;
            _provider = null;
        }

        oldProvider?.DisposeAsync().AsTask().GetAwaiter().GetResult();

        if (client is null)
        {
            return;
        }

        _taskCustody.SelectGateway(gatewayRecordId);
        var newProvider = new OpenClawChatDataProvider(
            new GatewayClientChatBridge(client, gatewayRecordId: gatewayRecordId), _post,
            ChatMetadataStore.DefaultToolMetaCacheFilePath, taskCustody: gatewayRecordId is null ? null : _taskCustody,
            taskGatewayId: gatewayRecordId);
        lock (_gate)
        {
            if (_disposed)
            {
                newProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return;
            }

            _provider = newProvider;
        }
    }

    public Task SpeakChatTextAsync(string text)
    {
        if (ShouldSuppressDuplicateManualSpeech(text))
        {
            return Task.CompletedTask;
        }

        // Manual "play" button — bypass mute (mute is for auto-read only)
        return SpeakConfiguredTextAsync(text, muteVoiceCapture: true, bypassMute: true);
    }

    public void StopGatewaySpeaking()
    {
        _gatewaySpeech.Stop();
        PublishSpeechState(new(GatewaySpeechPhase.Idle));
    }

    /// <summary>Requests cancellation of the current chat speech generation.</summary>
    public void StopSpeaking()
    {
        CancellationTokenSource retiring;
        Task cancellation;
        lock (_gate)
        {
            if (_disposed) return;
            retiring = _speechCancellation;
            _speechCancellation = new CancellationTokenSource();
            // Mark retirement before a fresh generation can enter. Callbacks
            // run asynchronously so they can admit recovery without this lock.
            cancellation = retiring.CancelAsync();
        }
        // Each chat playback already receives this token. Cancel only the
        // retiring generation; a global player interrupt could stop a newer
        // request admitted while cancellation callbacks are running.
        _ = DisposeRetiredSpeechCancellationAsync(retiring, cancellation);
    }

    private async Task DisposeRetiredSpeechCancellationAsync(CancellationTokenSource retiring, Task cancellation)
    {
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception ex) { _logger.Debug($"OpenClawChatCoordinator: cancellation callback failed: {ex.Message}"); }
        finally { retiring.Dispose(); }
    }

    public Task SpeakResponseAsync(string text, string? sessionKey = null) =>
        SpeakConfiguredTextAsync(text, muteVoiceCapture: true, bypassMute: false, responseTarget: sessionKey);

    private async Task SpeakConfiguredTextAsync(string text, bool muteVoiceCapture, bool bypassMute = false,
        string? responseTarget = null)
    {
        if (!SpeechSetupReadiness.IsChatTtsPlaybackReady(_settings) || (!bypassMute && IsMuted)) return;
        IDisposable? playbackMute = null;

        try
        {
            CancellationToken cancellationToken;
            bool useGatewayVoice;
            lock (_gate)
            {
                if (_disposed || !SpeechSetupReadiness.IsChatTtsPlaybackReady(_settings) || (!bypassMute && _isMuted)) return;
                cancellationToken = _speechCancellation.Token;
                useGatewayVoice = _settings.UseGatewayVoice;
                // Intent belongs to the App capture domain even when STT is
                // disabled and no VoiceService may be created yet.
                if (muteVoiceCapture && !useGatewayVoice)
                    playbackMute = _acquirePlaybackMute();
            }

            var speakText = ChatSpeechTextProjector.Project(text);
            if (string.IsNullOrWhiteSpace(speakText)) return;
            var speakArgs = new TtsSpeakArgs
            {
                Text = speakText,
                // Leave provider unset so TextToSpeechService treats this as
                // configured/default playback and can fall back when needed.
                Provider = null,
                Interrupt = true
            };

            if (useGatewayVoice)
            {
                var tts = _nodeServiceAccessor()?.TextToSpeech ?? GetFallbackTextToSpeechService();
                await _gatewaySpeech.SpeakAsync(speakText, manual: bypassMute,
                    (audio, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (muteVoiceCapture) playbackMute = _acquirePlaybackMute();
                        return tts.PlayGatewayAudioAsync(audio, token);
                    }, responseTarget, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _speakAsync(speakArgs, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (_settings.UseGatewayVoice) PublishSpeechState(new(GatewaySpeechPhase.Failed, Failure: GatewaySpeechFailure.PlaybackFailed));
            _logger.Warn("TTS response playback failed.");
        }
        finally
        {
            if (playbackMute is not null)
            {
                // Keep capture suppressed while the native player drains. This
                // tail is intentionally not cancelled by Stop or disposal.
                try { await Task.Delay(PlaybackMuteTail).ConfigureAwait(false); }
                finally { playbackMute.Dispose(); }
            }
        }
    }

    private TextToSpeechService GetFallbackTextToSpeechService()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _fallbackTextToSpeech ??= new TextToSpeechService(_logger, _settings);
        }
    }

    private bool ShouldSuppressDuplicateManualSpeech(string text)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_manualSpeechGate)
        {
            if (string.Equals(_lastManualSpeechText, text, StringComparison.Ordinal)
                && now - _lastManualSpeechAt < TimeSpan.FromSeconds(1))
            {
                return true;
            }

            _lastManualSpeechText = text;
            _lastManualSpeechAt = now;
            return false;
        }
    }

    public void Dispose()
    {
        OpenClawChatDataProvider? provider;
        TextToSpeechService? fallbackTextToSpeech;
        CancellationTokenSource speechCancellation;

        lock (_gate)
        {
            if (_disposed) return;
            speechCancellation = _speechCancellation;
            provider = _provider;
            fallbackTextToSpeech = _fallbackTextToSpeech;
            _provider = null;
            _fallbackTextToSpeech = null;
            _disposed = true;
        }

        _settings.Saved -= OnSettingsSaved;
        _gatewaySpeech.Dispose();
        SessionViewers.Dispose();
        NewChatSignal.Dispose();
        speechCancellation.Cancel();
        speechCancellation.Dispose();
        try { _stopPlayback(); }
        catch (Exception ex) { _logger.Debug($"OpenClawChatCoordinator: StopSpeaking during disposal failed: {ex.Message}"); }
        provider?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        fallbackTextToSpeech?.Dispose();
        _taskCustody.Clear();
    }
}
