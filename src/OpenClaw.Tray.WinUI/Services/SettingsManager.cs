using System;
using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Shared;
using OpenClaw.Shared.Audio;
using OpenClaw.Shared.Capabilities;
using OpenClaw.Shared.Mxc;
using OpenClawTray.Presentation;

namespace OpenClawTray.Services;

internal sealed class SettingsPersistenceConflictException()
    : InvalidOperationException("Settings changed in another writer. Reload before saving.");

/// <summary>Immutable presentation values and version captured by a successful settings commit.</summary>
public sealed class SettingsSavedEventArgs(SettingsSnapshot snapshot) : EventArgs
{
    public SettingsSnapshot Snapshot { get; } = snapshot;
}

/// <summary>
/// Manages application settings with JSON persistence.
/// </summary>
public class SettingsManager
{
    // OPENCLAW_TRAY_DATA_DIR overrides both this and App.DataPath so an isolated test
    // instance can run alongside the user's real tray without clobbering settings.
    private readonly string _settingsDirectory;
    private readonly string _settingsFilePath;
    private string? _persistedJson;
    private const string ProtectedSecretPrefix = "dpapi:";
    // v2: TTS provider migration (see MigrateTtsProvider).
    private const int CurrentSettingsSchemaVersion = 2;
    private static readonly byte[] ProtectedSecretEntropy = Encoding.UTF8.GetBytes("OpenClawTray.Settings.v1");
    public const string AppThemeSystem = "System";
    public const string AppThemeLight = "Light";
    public const string AppThemeDark = "Dark";

    public static string SettingsDirectoryPath => GetDefaultSettingsDirectory();
    public static string SettingsPath => Path.Combine(SettingsDirectoryPath, "settings.json");
    public string SettingsDirectory => _settingsDirectory;

    /// <summary>Raised after settings are persisted to disk.</summary>
    public event EventHandler<SettingsSavedEventArgs>? Saved;

    internal event EventHandler? PersistenceStateChanged;
    internal bool HasPersistenceConflict => _hasPersistenceConflict;
    private volatile bool _hasPersistenceConflict;

    private readonly object _saveLock = new();
    private long _saveVersion;
    private SettingsData _data = CreateDefaultData();
    public NodeSandboxPolicyStore SandboxPolicies { get; } = new(CreateDefaultData());
    private volatile bool _persistedSystemRunEnabled;
    private string? _preservedElevenLabsCipher;
    private string? _preservedMiniMaxCipher;

    // Connection
    public string GatewayUrl
    {
        get => _data.GatewayUrl ?? AppIdentity.SetupGatewayUrl;
        set
        {
            _data = _data with { GatewayUrl = value };
            HasPersistedGatewayUrl = !string.IsNullOrWhiteSpace(value);
        }
    }
    public bool UseSshTunnel { get => _data.UseSshTunnel; set => _data = _data with { UseSshTunnel = value }; }
    public string SshTunnelUser { get => _data.SshTunnelUser ?? ""; set => _data = _data with { SshTunnelUser = value }; }
    public string SshTunnelHost { get => _data.SshTunnelHost ?? ""; set => _data = _data with { SshTunnelHost = value }; }
    public int SshTunnelSshPort { get => IsValidPort(_data.SshTunnelSshPort) ? _data.SshTunnelSshPort : 22; set => _data = _data with { SshTunnelSshPort = value }; }
    public int SshTunnelRemotePort { get => _data.SshTunnelRemotePort <= 0 ? 18789 : _data.SshTunnelRemotePort; set => _data = _data with { SshTunnelRemotePort = value }; }
    public int SshTunnelLocalPort { get => _data.SshTunnelLocalPort <= 0 ? 18789 : _data.SshTunnelLocalPort; set => _data = _data with { SshTunnelLocalPort = value }; }
    /// <inheritdoc cref="SettingsData.BrowserControlPort"/>
    public int? BrowserControlPort { get => _data.BrowserControlPort; set => _data = _data with { BrowserControlPort = value }; }
    public string? LegacyToken { get; private set; }
    public string? LegacyBootstrapToken { get; private set; }
    /// <summary>
    /// True when settings.json stored a non-empty GatewayUrl. The in-memory
    /// default URL is not a saved gateway and must not receive legacy secrets.
    /// </summary>
    public bool HasPersistedGatewayUrl { get; private set; }

    /// <summary>
    /// Gateway URL last saved by the user, or null when none was saved.
    /// <see cref="GatewayUrl"/> fills in the setup default, so rollback must
    /// copy this value instead of the getter.
    /// </summary>
    internal string? PersistedGatewayUrl =>
        HasPersistedGatewayUrl && !string.IsNullOrWhiteSpace(_data.GatewayUrl)
            ? _data.GatewayUrl
            : null;

    public bool HasLegacyGatewayCredentials =>
        !string.IsNullOrWhiteSpace(LegacyToken) ||
        !string.IsNullOrWhiteSpace(LegacyBootstrapToken);

    // Startup
    public bool AutoStart { get => _data.AutoStart; set => _data = _data with { AutoStart = value }; }
    public bool GlobalHotkeyEnabled { get => _data.GlobalHotkeyEnabled; set => _data = _data with { GlobalHotkeyEnabled = value }; }
    /// <summary>
    /// One-shot gate: set to true after the post-onboarding "first-run" bootstrap
    /// kickoff message has been injected into the chat exactly once.
    /// </summary>
    public bool HasInjectedFirstRunBootstrap { get => _data.HasInjectedFirstRunBootstrap; set => _data = _data with { HasInjectedFirstRunBootstrap = value }; }

    // Notifications
    public bool ShowNotifications { get => _data.ShowNotifications; set => _data = _data with { ShowNotifications = value }; }
    public bool ShowDesktopCompanion { get => _data.ShowDesktopCompanion; set => _data = _data with { ShowDesktopCompanion = value }; }
    public bool DesktopCompanionOnlyWhenMinimized { get => _data.DesktopCompanionOnlyWhenMinimized; set => _data = _data with { DesktopCompanionOnlyWhenMinimized = value }; }
    public int DesktopCompanionScalePercent
    {
        get => _data.DesktopCompanionScalePercent;
        set => _data = _data with { DesktopCompanionScalePercent = NormalizeDesktopCompanionScale(value) };
    }
    public string NotificationSound { get => _data.NotificationSound ?? "Default"; set => _data = _data with { NotificationSound = value }; }
    
    // Notification filters
    public bool NotifyHealth { get => _data.NotifyHealth; set => _data = _data with { NotifyHealth = value }; }
    public bool NotifyUrgent { get => _data.NotifyUrgent; set => _data = _data with { NotifyUrgent = value }; }
    public bool NotifyReminder { get => _data.NotifyReminder; set => _data = _data with { NotifyReminder = value }; }
    public bool NotifyEmail { get => _data.NotifyEmail; set => _data = _data with { NotifyEmail = value }; }
    public bool NotifyCalendar { get => _data.NotifyCalendar; set => _data = _data with { NotifyCalendar = value }; }
    public bool NotifyBuild { get => _data.NotifyBuild; set => _data = _data with { NotifyBuild = value }; }
    public bool NotifyStock { get => _data.NotifyStock; set => _data = _data with { NotifyStock = value }; }
    public bool NotifyInfo { get => _data.NotifyInfo; set => _data = _data with { NotifyInfo = value }; }

    // Enhanced categorization
    public bool NotifyChatResponses { get => _data.NotifyChatResponses; set => _data = _data with { NotifyChatResponses = value }; }
    public bool PreferStructuredCategories { get => _data.PreferStructuredCategories; set => _data = _data with { PreferStructuredCategories = value }; }
    public List<OpenClaw.Shared.UserNotificationRule> UserRules
    {
        get => _data.UserRules ??= new();
        set => _data = _data with { UserRules = value ?? new() };
    }

    // User interface
    /// <summary>
    /// When true, host the legacy WebView2 gateway chat UI instead of the
    /// native Workspace chat surface.
    /// Default false (native).
    /// </summary>
    public bool UseLegacyWebChat { get => _data.UseLegacyWebChat; set => _data = _data with { UseLegacyWebChat = value }; }
    public bool ShowCompletedSessions { get => _data.ShowCompletedSessions; set => _data = _data with { ShowCompletedSessions = value }; }
    public string AppTheme { get => NormalizeAppTheme(_data.AppTheme); set => _data = _data with { AppTheme = NormalizeAppTheme(value) }; }
    /// <summary>Gateway theme and backdrop; the default value is persisted as absent so legacy files stay unchanged.</summary>
    public OpenClaw.Shared.Themes.AppearanceSettings Appearance
    {
        get => _data.Appearance ?? OpenClaw.Shared.Themes.AppearanceSettings.Default;
        set => _data = _data with { Appearance = value is null || value == OpenClaw.Shared.Themes.AppearanceSettings.Default ? null : value };
    }
    public bool? ShowDiagnosticsOverride { get => _data.ShowDiagnostics; set => _data = _data with { ShowDiagnostics = value }; }
    public bool ShowDiagnosticsEffective => _data.ShowDiagnostics ?? OpenClawTray.Helpers.DiagnosticsGate.BuildDefault;
    public string OpenTelemetryEndpoint { get => _data.OpenTelemetryEndpoint ?? ""; set => _data = _data with { OpenTelemetryEndpoint = NormalizeOptionalString(value) }; }
    public string OpenTelemetryProtocol { get => OpenTelemetryEndpointProtocol.Normalize(_data.OpenTelemetryProtocol); set => _data = _data with { OpenTelemetryProtocol = OpenTelemetryEndpointProtocol.Normalize(value) }; }

    // Node mode(gateway WebSocket connection — separate from MCP)
    public bool EnableNodeMode { get => _data.EnableNodeMode; set => _data = _data with { EnableNodeMode = value }; }
    /// <summary>Master switch for the focused inbound-pairing approval dialog + awareness toast.</summary>
    public bool ShowPairingApprovalDialog { get => _data.ShowPairingApprovalDialog; set => _data = _data with { ShowPairingApprovalDialog = value }; }
    public bool NodeCanvasEnabled { get => _data.NodeCanvasEnabled; set => _data = _data with { NodeCanvasEnabled = value }; }
    public bool NodeScreenEnabled { get => _data.NodeScreenEnabled; set => _data = _data with { NodeScreenEnabled = value }; }
    public bool NodeCameraEnabled { get => _data.NodeCameraEnabled; set => _data = _data with { NodeCameraEnabled = value }; }
    public bool ScreenRecordingConsentGiven { get => _data.ScreenRecordingConsentGiven; set => _data = _data with { ScreenRecordingConsentGiven = value }; }
    public bool CameraRecordingConsentGiven { get => _data.CameraRecordingConsentGiven; set => _data = _data with { CameraRecordingConsentGiven = value }; }
    public bool NodeLocationEnabled { get => _data.NodeLocationEnabled; set => _data = _data with { NodeLocationEnabled = value }; }
    public bool LocationConsentGiven { get => _data.LocationConsentGiven; set => _data = _data with { LocationConsentGiven = value }; }
    /// <summary>Fail-closed timeout (ms) for an unanswered capture consent prompt. See <see cref="SettingsData.CaptureConsentTimeoutMs"/>.</summary>
    public int CaptureConsentTimeoutMs { get => _data.CaptureConsentTimeoutMs; set => _data = _data with { CaptureConsentTimeoutMs = value }; }
    public bool NodeBrowserProxyEnabled { get => _data.NodeBrowserProxyEnabled; set => _data = _data with { NodeBrowserProxyEnabled = value }; }
    /// <summary>
    /// Master switch for the <c>system.run</c> / <c>system.run.prepare</c>
    /// commands. Per-command exec approvals still apply when this is on;
    /// flipping it off removes those commands from the declared capability
    /// entirely. Default <c>true</c> (backward compatible).
    /// </summary>
    public bool NodeSystemRunEnabled { get => _data.NodeSystemRunEnabled; set => _data = _data with { NodeSystemRunEnabled = value }; }
    // Revocations apply immediately; provisional grants cannot authorize a spawn before persistence.
    internal bool IsSystemRunPermissionGranted =>
        _persistedSystemRunEnabled && System.Threading.Volatile.Read(ref _data).NodeSystemRunEnabled;
    public bool NodeSttEnabled { get => _data.NodeSttEnabled; set => _data = _data with { NodeSttEnabled = value }; }
    /// <summary>STT language: "auto" for Whisper auto-detect, or a BCP-47 tag like "en-US".</summary>
    public string SttLanguage { get => string.IsNullOrWhiteSpace(_data.SttLanguage) ? "auto" : _data.SttLanguage; set => _data = _data with { SttLanguage = value }; }
    /// <summary>Whisper model size: "tiny", "base", or "small".</summary>
    public string SttModelName { get => string.IsNullOrWhiteSpace(_data.SttModelName) ? "base" : _data.SttModelName; set => _data = _data with { SttModelName = value }; }
    /// <summary>Seconds of silence before auto-submit in voice chat mode.</summary>
    public float SttSilenceTimeout { get => _data.SttSilenceTimeout > 0 ? _data.SttSilenceTimeout : 1.5f; set => _data = _data with { SttSilenceTimeout = value }; }
    /// <summary>Enable TTS playback of responses during voice sessions.</summary>
    public bool VoiceTtsEnabled { get => _data.VoiceTtsEnabled; set => _data = _data with { VoiceTtsEnabled = value }; }
    /// <summary>Show tool-call and usage chips inline in the chat timeline.</summary>
    public bool ShowChatToolCalls { get => _data.ShowChatToolCalls; set => _data = _data with { ShowChatToolCalls = value }; }
    /// <summary>Show supplied assistant reasoning in the chat timeline.</summary>
    public bool ShowChatThinking { get => _data.ShowChatThinking; set => _data = _data with { ShowChatThinking = value }; }
    /// <summary>Open chat web links outside Companion instead of in the Gateway-scoped browser panel.</summary>
    public bool OpenChatLinksExternally { get => _data.OpenChatLinksExternally; set => _data = _data with { OpenChatLinksExternally = value }; }
    /// <summary>Opt in to fetching passive previews for links hovered in chat.</summary>
    public bool ShowChatLinkPreviews { get => _data.ShowChatLinkPreviews; set => _data = _data with { ShowChatLinkPreviews = value }; }
    /// <summary>Play audio feedback chimes on listen start/stop.</summary>
    public bool VoiceAudioFeedback { get => _data.VoiceAudioFeedback; set => _data = _data with { VoiceAudioFeedback = value }; }
    public bool NodeTtsEnabled { get => _data.NodeTtsEnabled; set => _data = _data with { NodeTtsEnabled = value }; }
    /// <summary>
    /// Opt-in: lets any paired active gateway (local or remote) invoke the
    /// separately installed Windows Ollama service through this node's
    /// <c>local-inference</c> capability. Default <c>false</c>. Distinct
    /// from, and does not change, the app-managed Local AI gateway provider.
    /// </summary>
    public bool NodeOllamaInferenceEnabled { get => _data.NodeOllamaInferenceEnabled; set => _data = _data with { NodeOllamaInferenceEnabled = value }; }
    public bool UseGatewayVoice { get => _data.UseGatewayVoice; set => _data = _data with { UseGatewayVoice = value }; }
    public string TtsProvider { get => string.IsNullOrWhiteSpace(_data.TtsProvider) ? TtsCapability.KokoroProvider : _data.TtsProvider; set => _data = _data with { TtsProvider = value }; }
    public string TtsElevenLabsApiKey
    {
        get => _data.TtsElevenLabsApiKey ?? "";
        set => SetProtectedApiKey(value, cipher => _preservedElevenLabsCipher = cipher, () => _preservedElevenLabsCipher, stored => _data = _data with { TtsElevenLabsApiKey = stored });
    }
    public string TtsElevenLabsModel { get => _data.TtsElevenLabsModel ?? ""; set => _data = _data with { TtsElevenLabsModel = value }; }
    public string TtsElevenLabsVoiceId { get => _data.TtsElevenLabsVoiceId ?? ""; set => _data = _data with { TtsElevenLabsVoiceId = value }; }
    public string TtsMiniMaxApiKey
    {
        get => _data.TtsMiniMaxApiKey ?? "";
        set => SetProtectedApiKey(value, cipher => _preservedMiniMaxCipher = cipher, () => _preservedMiniMaxCipher, stored => _data = _data with { TtsMiniMaxApiKey = stored });
    }
    public string TtsMiniMaxModel { get => string.IsNullOrWhiteSpace(_data.TtsMiniMaxModel) ? MiniMaxTextToSpeechClient.DefaultModel : _data.TtsMiniMaxModel; set => _data = _data with { TtsMiniMaxModel = value }; }
    public string TtsMiniMaxVoiceId { get => _data.TtsMiniMaxVoiceId ?? ""; set => _data = _data with { TtsMiniMaxVoiceId = value }; }
    public string TtsMiniMaxRegion { get => string.IsNullOrWhiteSpace(_data.TtsMiniMaxRegion) ? MiniMaxTextToSpeechClient.GlobalRegion : _data.TtsMiniMaxRegion; set => _data = _data with { TtsMiniMaxRegion = value }; }
    public string TtsWindowsVoiceId { get => _data.TtsWindowsVoiceId ?? ""; set => _data = _data with { TtsWindowsVoiceId = value }; }
    /// <summary>Hub NavigationView pane expanded (true) vs compact (false). Default true.</summary>
    public bool HubNavPaneOpen { get => _data.HubNavPaneOpen; set => _data = _data with { HubNavPaneOpen = value }; }
    /// <summary>Piper voice identifier, e.g. "en_US-amy-low".</summary>
    public string TtsPiperVoiceId { get => string.IsNullOrWhiteSpace(_data.TtsPiperVoiceId) ? "en_US-amy-low" : _data.TtsPiperVoiceId; set => _data = _data with { TtsPiperVoiceId = value }; }
    /// <summary>Kokoro voice name, e.g. "af_maple".</summary>
    public string TtsKokoroVoiceId { get => string.IsNullOrWhiteSpace(_data.TtsKokoroVoiceId) ? KokoroModelManager.DefaultVoiceId : _data.TtsKokoroVoiceId; set => _data = _data with { TtsKokoroVoiceId = value }; }
    /// <summary>Background download of the selected Kokoro voice pack; cleared when the user deletes the pack.</summary>
    public bool TtsKokoroAutoDownload { get => _data.TtsKokoroAutoDownload; set => _data = _data with { TtsKokoroAutoDownload = value }; }
    // Local MCP HTTP server (independent of EnableNodeMode)
    public bool EnableMcpServer { get => _data.EnableMcpServer; set => _data = _data with { EnableMcpServer = value }; }
    // Automatic self-repair of app-owned setup-managed local WSL gateways (kill switch).
    public bool EnableManagedLocalGatewayAutoRepair { get => _data.EnableManagedLocalGatewayAutoRepair; set => _data = _data with { EnableManagedLocalGatewayAutoRepair = value }; }
    /// <summary>
    /// Hostnames the A2UI image renderer is allowed to fetch over HTTPS.
    /// Empty by default — agents can still ship inline data: images. The
    /// runtime never bypasses this list, so it is the single switch keeping
    /// agent JSON from issuing arbitrary outbound HTTP from the tray process.
    /// </summary>
    public List<string> A2UIImageHosts
    {
        get => _data.A2UIImageHosts ??= new();
        set => _data = _data with { A2UIImageHosts = value ?? new() };
    }
    public bool HasSeenActivityStreamTip { get => _data.HasSeenActivityStreamTip; set => _data = _data with { HasSeenActivityStreamTip = value }; }
    /// <summary>Detached copy of the local per-Gateway page pins; edits never alias persisted state.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, System.Collections.Immutable.ImmutableArray<string>> PinnedPagesByGateway =>
        ClonePinnedPages(_data.PinnedPagesByGateway)
            .ToImmutableDictionary(entry => entry.Key, entry => entry.Value.ToImmutableArray(), StringComparer.Ordinal);
    public System.Collections.Immutable.ImmutableArray<string> GetPinnedPages(string scopeKey) =>
        PinnedPagesByGateway.TryGetValue(OpenClawTray.Presentation.PinnedPages.ScopeKey(scopeKey), out var pins)
            ? pins : OpenClawTray.Presentation.PinnedPages.DefaultPins;
    public void TogglePinnedPage(string scopeKey, string tag, bool pinned)
    {
        if (OpenClawTray.Presentation.PinnedPages.Find(tag) is null)
            return;
        var key = OpenClawTray.Presentation.PinnedPages.ScopeKey(scopeKey);
        var all = ClonePinnedPages(_data.PinnedPagesByGateway);
        IEnumerable<string> current = all.TryGetValue(key, out var stored)
            ? stored : OpenClawTray.Presentation.PinnedPages.DefaultPins;
        var next = OpenClawTray.Presentation.PinnedPages.Toggle(current, tag, pinned);
        all[key] = [.. next];
        _data = _data with { PinnedPagesByGateway = all.Count == 0 ? null : all };
    }
    public void SetPinnedPages(string scopeKey, IEnumerable<string>? tags)
    {
        var key = OpenClawTray.Presentation.PinnedPages.ScopeKey(scopeKey);
        var all = ClonePinnedPages(_data.PinnedPagesByGateway);
        var normalized = OpenClawTray.Presentation.PinnedPages.Normalize(tags);
        all[key] = [.. normalized];
        _data = _data with { PinnedPagesByGateway = all.Count == 0 ? null : all };
    }
    private static Dictionary<string, List<string>>? NullIfEmpty(Dictionary<string, List<string>> pins) =>
        pins.Count == 0 ? null : pins;

    public void SetHomeTab(string? scopeKey, string tag)
    {
        var all = CloneHomeTabs(_data.HomeTabByGateway);
        all[OpenClawTray.Presentation.PinnedPages.ScopeKey(scopeKey)] =
            OpenClawTray.Presentation.WorkspaceHomeTabs.Tag(OpenClawTray.Presentation.WorkspaceHomeTabs.Parse(tag));
        _data = _data with { HomeTabByGateway = all };
    }

    private static Dictionary<string, string>? CloneHomeTabs(Dictionary<string, string>? source, bool nullIfEmpty)
    {
        var clone = CloneHomeTabs(source);
        return nullIfEmpty && clone.Count == 0 ? null : clone;
    }

    private static Dictionary<string, string> CloneHomeTabs(Dictionary<string, string>? source)
    {
        var clone = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source is null) return clone;
        foreach (var (key, tag) in source)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(tag)) continue;
            clone[key.Trim()] = tag.Trim();
        }
        return clone;
    }

    private static Dictionary<string, List<string>> ClonePinnedPages(Dictionary<string, List<string>>? source)
    {
        var clone = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (source is null) return clone;
        foreach (var (key, tags) in source)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var normalized = OpenClawTray.Presentation.PinnedPages.Normalize(tags);
            clone[key.Trim()] = [.. normalized];
        }
        return clone;
    }
    public string SkippedUpdateTag { get => _data.SkippedUpdateTag ?? ""; set => _data = _data with { SkippedUpdateTag = value }; }
    public string? PreferredGatewayId { get => _data.PreferredGatewayId; set => _data = _data with { PreferredGatewayId = value }; }

    // ── MXC sandbox ─────────────────────────────────────────────────────
    /// <summary>Personal-file scope enforced during MXC execution; null allows first-run preset initialization.</summary>
    public SystemRunFilesystemScope? SystemRunFilesystemScope { get => _data.SystemRunFilesystemScope; set => _data = _data with { SystemRunFilesystemScope = value }; }
    public void ApplySystemRunPreset(SystemRunAccessPreset preset) => _data = SystemRunPermissionPresets.Apply(_data, preset);
    public SettingsData SnapshotSystemRunSettings() => OpenClaw.Shared.Mxc.MxcRequestBuilder.Snapshot(_data);
    public string SystemRunPolicyFingerprint => OpenClaw.Shared.Mxc.MxcRequestBuilder.Fingerprint(SnapshotSystemRunSettings());
    /// <summary>When sandboxed, allow system.run commands to reach the public internet. Default false.</summary>
    public bool SystemRunAllowOutbound { get => _data.SystemRunAllowOutbound; set => _data = _data with { SystemRunAllowOutbound = value }; }
    // ── MXC sandbox: additional knobs (Sandbox page) ─────────────────
    public SandboxClipboardMode SandboxClipboard { get => _data.SandboxClipboard; set => _data = _data with { SandboxClipboard = value }; }
    public SandboxFolderAccess? SandboxDocumentsAccess { get => _data.SandboxDocumentsAccess; set => _data = _data with { SandboxDocumentsAccess = value, SystemRunFilesystemScope = _data.SystemRunFilesystemScope ?? OpenClaw.Shared.SystemRunFilesystemScope.SelectedFolders }; }
    public SandboxFolderAccess? SandboxDownloadsAccess { get => _data.SandboxDownloadsAccess; set => _data = _data with { SandboxDownloadsAccess = value, SystemRunFilesystemScope = _data.SystemRunFilesystemScope ?? OpenClaw.Shared.SystemRunFilesystemScope.SelectedFolders }; }
    public SandboxFolderAccess? SandboxDesktopAccess { get => _data.SandboxDesktopAccess; set => _data = _data with { SandboxDesktopAccess = value, SystemRunFilesystemScope = _data.SystemRunFilesystemScope ?? OpenClaw.Shared.SystemRunFilesystemScope.SelectedFolders }; }
    public List<SandboxCustomFolder> SandboxCustomFolders
    {
        get => CloneSandboxCustomFolders(_data.SandboxCustomFolders);
        set => _data = _data with
        {
            SandboxCustomFolders = CloneSandboxCustomFolders(value),
            SystemRunFilesystemScope = _data.SystemRunFilesystemScope ?? OpenClaw.Shared.SystemRunFilesystemScope.SelectedFolders,
        };
    }
    public int SandboxTimeoutMs { get => _data.SandboxTimeoutMs > 0 ? _data.SandboxTimeoutMs : 30_000; set => _data = _data with { SandboxTimeoutMs = value }; }
    public long SandboxMaxOutputBytes { get => _data.SandboxMaxOutputBytes > 0 ? _data.SandboxMaxOutputBytes : 4 * 1024 * 1024; set => _data = _data with { SandboxMaxOutputBytes = value }; }
    public string? SandboxUploadStagingPath { get => _data.SandboxUploadStagingPath; set => _data = _data with { SandboxUploadStagingPath = value }; }
    public long SandboxMaxTransferBytes { get => _data.SandboxMaxTransferBytes; set => _data = _data with { SandboxMaxTransferBytes = value }; }

    public SettingsManager() : this(GetDefaultSettingsDirectory())
    {
    }

    public SettingsManager(string settingsDirectory)
    {
        if (string.IsNullOrWhiteSpace(settingsDirectory))
            throw new ArgumentException("Settings directory cannot be empty.", nameof(settingsDirectory));

        _settingsDirectory = settingsDirectory;
        _settingsFilePath = Path.Combine(settingsDirectory, "settings.json");
        Load();
    }

    private static string GetDefaultSettingsDirectory()
    {
        return AppIdentity.ResolveRoamingDataDirectory();
    }

    public void Load()
    {
        var loadSucceeded = false;
        var conflictCleared = false;
        lock (_saveLock)
        {
        using var lease = PersistenceFileLease.Acquire(_settingsFilePath);
        _persistedJson = null;
        LegacyToken = null;
        LegacyBootstrapToken = null;
        _persistedSystemRunEnabled = false;
        HasPersistedGatewayUrl = false;
        _preservedElevenLabsCipher = null;
        _preservedMiniMaxCipher = null;
        _data = CreateDefaultData();

        try
        {
            if (File.Exists(_settingsFilePath))
            {
                var json = File.ReadAllText(_settingsFilePath);
                _persistedJson = json;
                LoadLegacyGatewayCredentials(json);
                var loaded = SettingsData.FromJson(json);
                if (loaded != null)
                {
                    _data = NormalizeLoadedData(loaded, _settingsDirectory, json);
                }
            }
            _persistedSystemRunEnabled = _data.NodeSystemRunEnabled;
            SandboxPolicies.Persist(_data, () => { });
            loadSucceeded = true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to load settings: {ex.Message}");
            LegacyToken = null;
            LegacyBootstrapToken = null;
            HasPersistedGatewayUrl = false;
            _preservedElevenLabsCipher = null;
            _preservedMiniMaxCipher = null;
        }
        if (loadSucceeded && _hasPersistenceConflict)
        {
            _hasPersistenceConflict = false;
            conflictCleared = true;
        }
        }
        if (conflictCleared) NotifyPersistenceStateChanged();
    }

    private static SettingsData CreateDefaultData() => new()
    {
        SettingsSchemaVersion = CurrentSettingsSchemaVersion,
        GatewayUrl = AppIdentity.SetupGatewayUrl,
        UseSshTunnel = false,
        SshTunnelUser = "",
        SshTunnelHost = "",
        SshTunnelSshPort = 22,
        SshTunnelRemotePort = 18789,
        SshTunnelLocalPort = 18789,
        AutoStart = true,
        GlobalHotkeyEnabled = true,
        HasInjectedFirstRunBootstrap = false,
        ShowNotifications = true,
        NotificationSound = "Default",
        NotifyHealth = true,
        NotifyUrgent = true,
        NotifyReminder = true,
        NotifyEmail = true,
        NotifyCalendar = true,
        NotifyBuild = true,
        NotifyStock = true,
        NotifyInfo = true,
        NotifyChatResponses = true,
        PreferStructuredCategories = true,
        UserRules = new(),
        UseLegacyWebChat = false,
        ShowCompletedSessions = false,
        AppTheme = AppThemeSystem,
        OpenTelemetryEndpoint = null,
        OpenTelemetryProtocol = OpenTelemetryEndpointProtocol.Grpc,
        EnableNodeMode = false,
        NodeCanvasEnabled = true,
        NodeScreenEnabled = true,
        NodeCameraEnabled = true,
        ScreenRecordingConsentGiven = false,
        CameraRecordingConsentGiven = false,
        NodeLocationEnabled = true,
        LocationConsentGiven = false,
        NodeBrowserProxyEnabled = true,
        NodeSystemRunEnabled = true,
        NodeSttEnabled = false,
        SttLanguage = "auto",
        SttModelName = "base",
        SttSilenceTimeout = 1.5f,
        VoiceTtsEnabled = false,
        VoiceAudioFeedback = true,
        NodeTtsEnabled = false,
        NodeOllamaInferenceEnabled = false,
        TtsProvider = TtsCapability.KokoroProvider,
        TtsElevenLabsApiKey = "",
        TtsElevenLabsModel = "",
        TtsElevenLabsVoiceId = "",
        TtsMiniMaxApiKey = "",
        TtsMiniMaxModel = MiniMaxTextToSpeechClient.DefaultModel,
        TtsMiniMaxVoiceId = "",
        TtsMiniMaxRegion = MiniMaxTextToSpeechClient.GlobalRegion,
        TtsWindowsVoiceId = "",
        HubNavPaneOpen = true,
        TtsPiperVoiceId = "en_US-amy-low",
        TtsKokoroVoiceId = KokoroModelManager.DefaultVoiceId,
        TtsKokoroAutoDownload = true,
        EnableMcpServer = false,
        A2UIImageHosts = new(),
        PinnedPagesByGateway = null,
        HomeTabByGateway = null,
        HasSeenActivityStreamTip = false,
        SkippedUpdateTag = "",
        PreferredGatewayId = null,
        SystemRunFilesystemScope = null,
        SystemRunAllowOutbound = false,
        SandboxClipboard = SandboxClipboardMode.None,
        SandboxDocumentsAccess = null,
        SandboxDownloadsAccess = null,
        SandboxDesktopAccess = null,
        SandboxCustomFolders = new(),
        SandboxTimeoutMs = 30_000,
        SandboxMaxOutputBytes = 4 * 1024 * 1024
    };

    private SettingsData NormalizeLoadedData(SettingsData loaded, string settingsDirectory, string? rawJson)
    {
        using var document = rawJson is null ? null : JsonDocument.Parse(rawJson);
        var legacyScope = document is null ||
            !document.RootElement.TryGetProperty(nameof(SettingsData.SystemRunFilesystemScope), out _);
        var defaults = CreateDefaultData();
        var elevenLabs = PreserveFailedSecret(loaded.TtsElevenLabsApiKey);
        var miniMax = PreserveFailedSecret(loaded.TtsMiniMaxApiKey);
        _preservedElevenLabsCipher = elevenLabs.Preserved;
        _preservedMiniMaxCipher = miniMax.Preserved;
        var data = loaded with
        {
            SettingsSchemaVersion = CurrentSettingsSchemaVersion,
            GatewayUrl = loaded.GatewayUrl,
            SshTunnelUser = loaded.SshTunnelUser ?? defaults.SshTunnelUser,
            SshTunnelHost = loaded.SshTunnelHost ?? defaults.SshTunnelHost,
            SshTunnelSshPort = IsValidPort(loaded.SshTunnelSshPort) ? loaded.SshTunnelSshPort : defaults.SshTunnelSshPort,
            SshTunnelRemotePort = loaded.SshTunnelRemotePort <= 0 ? defaults.SshTunnelRemotePort : loaded.SshTunnelRemotePort,
            SshTunnelLocalPort = loaded.SshTunnelLocalPort <= 0 ? defaults.SshTunnelLocalPort : loaded.SshTunnelLocalPort,
            NotificationSound = loaded.NotificationSound ?? defaults.NotificationSound,
            DesktopCompanionScalePercent = NormalizeDesktopCompanionScale(loaded.DesktopCompanionScalePercent),
            SttLanguage = string.IsNullOrWhiteSpace(loaded.SttLanguage) ? defaults.SttLanguage : loaded.SttLanguage,
            SttModelName = string.IsNullOrWhiteSpace(loaded.SttModelName) ? defaults.SttModelName : loaded.SttModelName,
            SttSilenceTimeout = loaded.SttSilenceTimeout > 0 ? loaded.SttSilenceTimeout : defaults.SttSilenceTimeout,
            TtsProvider = MigrateTtsProvider(loaded, settingsDirectory, defaults.TtsProvider),
            TtsElevenLabsApiKey = elevenLabs.Plaintext ?? defaults.TtsElevenLabsApiKey,
            TtsElevenLabsModel = loaded.TtsElevenLabsModel ?? defaults.TtsElevenLabsModel,
            TtsElevenLabsVoiceId = loaded.TtsElevenLabsVoiceId ?? defaults.TtsElevenLabsVoiceId,
            TtsMiniMaxApiKey = miniMax.Plaintext ?? defaults.TtsMiniMaxApiKey,
            TtsMiniMaxModel = loaded.TtsMiniMaxModel ?? defaults.TtsMiniMaxModel,
            TtsMiniMaxVoiceId = loaded.TtsMiniMaxVoiceId ?? defaults.TtsMiniMaxVoiceId,
            TtsMiniMaxRegion = loaded.TtsMiniMaxRegion ?? defaults.TtsMiniMaxRegion,
            TtsWindowsVoiceId = loaded.TtsWindowsVoiceId ?? defaults.TtsWindowsVoiceId,
            TtsPiperVoiceId = string.IsNullOrWhiteSpace(loaded.TtsPiperVoiceId) ? defaults.TtsPiperVoiceId : loaded.TtsPiperVoiceId,
            TtsKokoroVoiceId = string.IsNullOrWhiteSpace(loaded.TtsKokoroVoiceId) ? defaults.TtsKokoroVoiceId : loaded.TtsKokoroVoiceId,
            A2UIImageHosts = loaded.A2UIImageHosts is { Count: > 0 } hosts ? new List<string>(hosts) : new(),
            PinnedPagesByGateway = NullIfEmpty(ClonePinnedPages(loaded.PinnedPagesByGateway)),
            HomeTabByGateway = CloneHomeTabs(loaded.HomeTabByGateway, nullIfEmpty: true),
            SkippedUpdateTag = loaded.SkippedUpdateTag ?? defaults.SkippedUpdateTag,
            PreferredGatewayId = loaded.PreferredGatewayId ?? defaults.PreferredGatewayId,
            AppTheme = NormalizeAppTheme(loaded.AppTheme),
            ShowDiagnostics = loaded.ShowDiagnostics,
            OpenTelemetryEndpoint = NormalizeOptionalString(loaded.OpenTelemetryEndpoint),
            OpenTelemetryProtocol = OpenTelemetryEndpointProtocol.Normalize(loaded.OpenTelemetryProtocol),
            UserRules = loaded.UserRules != null ? new List<UserNotificationRule>(loaded.UserRules) : new(),
            SandboxCustomFolders = CloneSandboxCustomFolders(loaded.SandboxCustomFolders),
            SystemRunFilesystemScope = loaded.SystemRunFilesystemScope is { } scope && Enum.IsDefined(scope)
                ? scope : legacyScope || loaded.SystemRunFilesystemScope is not null
                    ? OpenClaw.Shared.SystemRunFilesystemScope.SelectedFolders : null,
            SandboxTimeoutMs = loaded.SandboxTimeoutMs > 0 ? loaded.SandboxTimeoutMs : defaults.SandboxTimeoutMs,
            SandboxMaxOutputBytes = loaded.SandboxMaxOutputBytes > 0 ? loaded.SandboxMaxOutputBytes : defaults.SandboxMaxOutputBytes,
            SandboxMaxTransferBytes = loaded.SandboxMaxTransferBytes is > 0 and <= OpenClaw.Shared.FileTransfer.FileLimits.MaximumTransferBytes
                ? loaded.SandboxMaxTransferBytes : defaults.SandboxMaxTransferBytes,
            McpOnlyMode = null
        };

        if (legacyScope)
        {
            foreach (var folder in data.SandboxCustomFolders ?? [])
                if (folder.Access != SandboxFolderAccess.NoAccess &&
                    OpenClaw.Shared.Mxc.MxcRequestBuilder.LegacyGrantWasFiltered(folder.Path, _settingsDirectory))
                    folder.Access = SandboxFolderAccess.Blocked;
            data.SandboxDocumentsAccess = PreserveLegacyFolder(Environment.SpecialFolder.MyDocuments, data.SandboxDocumentsAccess);
            data.SandboxDesktopAccess = PreserveLegacyFolder(Environment.SpecialFolder.Desktop, data.SandboxDesktopAccess);
            if (data.SandboxDownloadsAccess is not null and not SandboxFolderAccess.NoAccess)
            {
                try
                {
                    if (OpenClaw.Shared.Mxc.MxcRequestBuilder.LegacyGrantWasFiltered(
                        OpenClaw.Shared.Mxc.MxcRequestBuilder.ResolveDownloadsFolder(), _settingsDirectory))
                        data.SandboxDownloadsAccess = SandboxFolderAccess.Blocked;
                }
                catch (Exception ex) when (ex is NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
                { data.SandboxDownloadsAccess = SandboxFolderAccess.Blocked; }
            }
        }

        SandboxFolderAccess? PreserveLegacyFolder(Environment.SpecialFolder folder, SandboxFolderAccess? access) =>
            access is not null and not SandboxFolderAccess.NoAccess && OpenClaw.Shared.Mxc.MxcRequestBuilder.LegacyGrantWasFiltered(
                Environment.GetFolderPath(folder), _settingsDirectory) ? SandboxFolderAccess.Blocked : access;

        // Legacy McpOnlyMode migration:
        //   true  -> node off (no gateway), MCP on
        //   false -> leave MCP off; the user has not opted in to a local HTTP server.
        if (loaded.McpOnlyMode is true)
        {
            data = data with
            {
                EnableMcpServer = true,
                EnableNodeMode = false
            };
        }

        return data;
    }

    /// <summary>
    /// Schema v1 files resolved a missing provider to Piper, and setup writes settings.json
    /// without a provider, so fresh setup installs landed on Piper with no voice and spoke
    /// through the Windows fallback. On the first v2 load a Piper choice with no downloaded
    /// voice moves to Kokoro; a working Piper voice is kept, and later choices stick.
    /// </summary>
    private static string MigrateTtsProvider(SettingsData loaded, string settingsDirectory, string defaultProvider)
    {
        if (string.IsNullOrWhiteSpace(loaded.TtsProvider))
            return defaultProvider;
        if (loaded.SettingsSchemaVersion >= 2
            || !string.Equals(loaded.TtsProvider.Trim(), TtsCapability.PiperProvider, StringComparison.OrdinalIgnoreCase))
            return loaded.TtsProvider;

        var piperVoiceId = string.IsNullOrWhiteSpace(loaded.TtsPiperVoiceId) ? "en_US-amy-low" : loaded.TtsPiperVoiceId;
        try
        {
            if (new PiperVoiceManager(settingsDirectory, new AppLogger()).IsVoiceDownloaded(piperVoiceId))
                return loaded.TtsProvider;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Piper voice check during settings migration failed: {ex.Message}");
            return loaded.TtsProvider;
        }

        Logger.Info("Settings migration: Piper had no downloaded voice; TTS provider set to Kokoro");
        return defaultProvider;
    }

    private static bool IsValidPort(int port) => port is >= 1 and <= 65535;

    private static List<SandboxCustomFolder> CloneSandboxCustomFolders(IEnumerable<SandboxCustomFolder>? folders) =>
        folders is null
            ? new List<SandboxCustomFolder>()
            : folders
                .Select(folder => new SandboxCustomFolder
                {
                    Path = folder.Path,
                    Access = folder.Access
                })
                .ToList();

    private void LoadLegacyGatewayCredentials(string json)
    {
        LegacyToken = null;
        LegacyBootstrapToken = null;
        HasPersistedGatewayUrl = false;

        try
        {
            using var document = JsonDocument.Parse(json);
            HasPersistedGatewayUrl = !string.IsNullOrWhiteSpace(
                ReadLegacyString(document.RootElement, "GatewayUrl"));
            if (!HasPersistedGatewayUrl)
                return;

            LegacyToken = ReadLegacyString(document.RootElement, "Token");
            LegacyBootstrapToken = ReadLegacyString(document.RootElement, "BootstrapToken");
        }
        // slopwatch-ignore: SW003 Optional persisted state fallback is intentional; caller continues with defaults or prior state.
        catch (JsonException)
        {
            // SettingsData.FromJson handles invalid settings by falling back to defaults.
        }
    }

    private static string? ReadLegacyString(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
    }

    /// <summary>
    /// Creates a detached snapshot of current settings. No DPAPI protection is
    /// applied here; Save applies it to a second clone for on-disk storage only.
    /// </summary>
    public SettingsData ToSettingsData() => _data with
    {
        GatewayUrl = HasPersistedGatewayUrl ? _data.GatewayUrl : null,
        SshTunnelUser = SshTunnelUser,
        SshTunnelHost = SshTunnelHost,
        SshTunnelRemotePort = SshTunnelRemotePort,
        SshTunnelLocalPort = SshTunnelLocalPort,
        NotificationSound = NotificationSound,
        SttLanguage = SttLanguage,
        SttModelName = SttModelName,
        SttSilenceTimeout = SttSilenceTimeout,
        TtsProvider = TtsProvider,
        TtsElevenLabsApiKey = TtsElevenLabsApiKey,
        TtsElevenLabsModel = string.IsNullOrWhiteSpace(TtsElevenLabsModel) ? null : TtsElevenLabsModel,
        TtsElevenLabsVoiceId = string.IsNullOrWhiteSpace(TtsElevenLabsVoiceId) ? null : TtsElevenLabsVoiceId,
        TtsMiniMaxApiKey = TtsMiniMaxApiKey,
        TtsMiniMaxModel = string.IsNullOrWhiteSpace(TtsMiniMaxModel) ? MiniMaxTextToSpeechClient.DefaultModel : TtsMiniMaxModel,
        TtsMiniMaxVoiceId = string.IsNullOrWhiteSpace(TtsMiniMaxVoiceId) ? null : TtsMiniMaxVoiceId,
        TtsMiniMaxRegion = string.IsNullOrWhiteSpace(TtsMiniMaxRegion) ? MiniMaxTextToSpeechClient.GlobalRegion : TtsMiniMaxRegion,
        TtsWindowsVoiceId = string.IsNullOrWhiteSpace(TtsWindowsVoiceId) ? null : TtsWindowsVoiceId,
        TtsPiperVoiceId = TtsPiperVoiceId,
        TtsKokoroVoiceId = TtsKokoroVoiceId,
        TtsKokoroAutoDownload = TtsKokoroAutoDownload,
        AppTheme = AppTheme,
        ShowDiagnostics = ShowDiagnosticsOverride,
        OpenTelemetryEndpoint = NormalizeOptionalString(OpenTelemetryEndpoint),
        OpenTelemetryProtocol = OpenTelemetryEndpointProtocol.Normalize(OpenTelemetryProtocol),
        A2UIImageHosts = A2UIImageHosts.Count == 0 ? null : new List<string>(A2UIImageHosts),
        PinnedPagesByGateway = NullIfEmpty(ClonePinnedPages(_data.PinnedPagesByGateway)),
        HomeTabByGateway = CloneHomeTabs(_data.HomeTabByGateway, nullIfEmpty: true),
        SkippedUpdateTag = string.IsNullOrWhiteSpace(SkippedUpdateTag) ? null : SkippedUpdateTag,
        PreferredGatewayId = string.IsNullOrWhiteSpace(PreferredGatewayId) ? null : PreferredGatewayId,
        UserRules = new List<UserNotificationRule>(UserRules),
        SandboxCustomFolders = SandboxCustomFolders.Count == 0 ? null : CloneSandboxCustomFolders(SandboxCustomFolders),
        SandboxTimeoutMs = SandboxTimeoutMs,
        SandboxMaxOutputBytes = SandboxMaxOutputBytes,
        SandboxUploadStagingPath = SandboxUploadStagingPath,
        SandboxMaxTransferBytes = SandboxMaxTransferBytes,
        McpOnlyMode = null
    };

    private static int NormalizeDesktopCompanionScale(int value)
    {
        var normalized = DesktopCompanionScale.Normalize(value);
        if (value != normalized)
            Logger.Warn($"Desktop lobster scale {value}% was adjusted to the supported size {normalized}%.");
        return normalized;
    }

    public static string NormalizeAppTheme(string? value)
    {
        if (string.Equals(value, AppThemeLight, StringComparison.OrdinalIgnoreCase))
            return AppThemeLight;
        if (string.Equals(value, AppThemeDark, StringComparison.OrdinalIgnoreCase))
            return AppThemeDark;
        return AppThemeSystem;
    }

    private static string? NormalizeOptionalString(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Save()
    {
        try
        {
            SaveOrThrow();
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to save settings: {ex.Message}");
        }
    }

    internal void SaveOrThrow()
    {
        PersistAndNotify(null);
    }

    internal SettingsSnapshot CapturePresentationSnapshot()
    {
        lock (_saveLock)
            return SettingsSnapshot.FromData(ToSettingsData(), _saveVersion);
    }

    private void PersistAndNotify(Action? edit)
    {
        Exception? failure = null;
        SettingsSavedEventArgs? notification = null;
        var notifyConflict = false;
        lock (_saveLock)
        {
            var before = edit is null ? null : ToSettingsData();
            var hadPersistedGatewayUrl = HasPersistedGatewayUrl;
            try
            {
                edit?.Invoke();
                notification = new SettingsSavedEventArgs(SaveCore());
                notifyConflict = _hasPersistenceConflict;
                _hasPersistenceConflict = false;
            }
            catch (Exception ex)
            {
                if (before is not null)
                {
                    _data = before;
                    HasPersistedGatewayUrl = hadPersistedGatewayUrl && !string.IsNullOrWhiteSpace(before.GatewayUrl);
                }
                if (ex is SettingsPersistenceConflictException)
                {
                    _hasPersistenceConflict = true;
                    notifyConflict = true;
                }
                failure = ex;
            }
        }
        // Persistence and policy publication precede every external notification.
        if (notifyConflict) NotifyPersistenceStateChanged();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        Logger.Info("Settings saved");
        try { Saved?.Invoke(this, notification!); }
        catch (Exception ex)
        {
            Logger.Warn($"Settings saved, but a notification subscriber failed: {ex.Message}");
        }
    }

    private void NotifyPersistenceStateChanged()
    {
        try { PersistenceStateChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception)
        {
            Logger.Warn("A settings persistence notification subscriber failed.");
        }
    }

    // Retry has no save, so it must independently reject stale removal intent.
    // Release both locks before notifying the UI or calling Windows.
    internal bool ReadAutoStartForRetry()
    {
        lock (_saveLock)
        {
            using var lease = PersistenceFileLease.Acquire(_settingsFilePath);
            var current = ReadCurrentSettingsJson();
            if (current == _persistedJson)
            {
                if (AutoStart) return true;
                if (SettingsData.FromJson(current)?.AutoStart == false) return false;
                throw new InvalidOperationException("The saved startup preference could not be confirmed as Off.");
            }
            _hasPersistenceConflict = true;
        }

        NotifyPersistenceStateChanged();
        throw new SettingsPersistenceConflictException();
    }

    private string? ReadCurrentSettingsJson() =>
        File.Exists(_settingsFilePath) ? File.ReadAllText(_settingsFilePath) : null;

    private SettingsSnapshot SaveCore()
    {
        lock (_saveLock)
        {
            using (PersistenceFileLease.Acquire(_settingsFilePath))
            {
            var current = ReadCurrentSettingsJson();
            if (current != _persistedJson)
                throw new SettingsPersistenceConflictException();
            Directory.CreateDirectory(_settingsDirectory);
            // Lock the tray data dir to current user + SYSTEM + Administrators —
            // it co-locates the MCP bearer token, settings.json (which embeds
            // gateway/bootstrap credentials), and diagnostics jsonl. Other apps
            // running as the same user could otherwise read these freely.
            OpenClaw.Shared.Mcp.McpAuthToken.TryRestrictDataDirectoryAcl(_settingsDirectory);

            var data = ToSettingsData();
            var sandboxSnapshot = MxcRequestBuilder.Snapshot(data);
            var notificationSnapshot = SettingsSnapshot.FromData(data, _saveVersion + 1);
            // Apply DPAPI protection to the API key for on-disk storage only.
            // A failed decrypt keeps the original ciphertext so this save cannot
            // replace it with null.
            data.TtsElevenLabsApiKey = _preservedElevenLabsCipher ?? ProtectSettingSecret(data.TtsElevenLabsApiKey);
            data.TtsMiniMaxApiKey = _preservedMiniMaxCipher ?? ProtectSettingSecret(data.TtsMiniMaxApiKey);

            var json = data.ToJson();
            if (current is not null)
            {
                try
                {
                    using var existing = JsonDocument.Parse(current);
                    if (existing.RootElement.ValueKind != JsonValueKind.Object)
                        throw new JsonException("The saved settings root must be an object.");
                    var known = JsonSerializer.SerializeToElement(data).EnumerateObject()
                        .Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var output = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
                    foreach (var property in existing.RootElement.EnumerateObject())
                        if (!known.Contains(property.Name) &&
                            !property.Name.Equals("Token", StringComparison.OrdinalIgnoreCase) &&
                            !property.Name.Equals("BootstrapToken", StringComparison.OrdinalIgnoreCase) &&
                            !property.Name.Equals("SystemRunSandboxEnabled", StringComparison.OrdinalIgnoreCase) &&
                            !property.Name.Equals("SystemRunAllowWindowsUi", StringComparison.OrdinalIgnoreCase) &&
                            !property.Name.Equals("SystemRunBlockHostFallbackWhenMxcUnavailable", StringComparison.OrdinalIgnoreCase))
                            output[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
                    json = output.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                }
                catch (JsonException)
                {
                    Logger.Warn("Replacing unchanged invalid settings JSON with current settings.");
                }
            }
            var temp = _settingsFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json);
                SandboxPolicies.Persist(sandboxSnapshot, () =>
                {
                    File.Move(temp, _settingsFilePath, overwrite: true);
                    _persistedJson = json;
                    _persistedSystemRunEnabled = data.NodeSystemRunEnabled;
                    _saveVersion = notificationSnapshot.Version;
                });
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            return notificationSnapshot;
            }

        }

    }

    internal void UpdateAndSave(Action edit)
    {
        PersistAndNotify(edit);
    }

    private readonly record struct LoadedSettingSecret(string? Plaintext, string? Preserved);

    private static LoadedSettingSecret PreserveFailedSecret(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored) ||
            !stored.StartsWith(ProtectedSecretPrefix, StringComparison.Ordinal))
        {
            return new(stored, null);
        }

        var plain = UnprotectSettingSecret(stored);
        return plain is null ? new(null, stored) : new(plain, null);
    }

    private static void SetProtectedApiKey(
        string? value,
        Action<string?> setPreserved,
        Func<string?> getPreserved,
        Action<string?> storePlaintext)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (getPreserved() is null)
                storePlaintext(value);
            return;
        }

        setPreserved(null);
        storePlaintext(value);
    }

    internal static string? ProtectSettingSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Data Protection API is required for protected settings secrets.");

        var bytes = Encoding.UTF8.GetBytes(value);
        var protectedBytes = ProtectedData.Protect(bytes, ProtectedSecretEntropy, DataProtectionScope.CurrentUser);
        return ProtectedSecretPrefix + Convert.ToBase64String(protectedBytes);
    }

    internal static bool CanProtectSettingSecretsForCurrentUser()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            var bytes = Encoding.UTF8.GetBytes("openclaw-dpapi-probe");
            var protectedBytes = ProtectedData.Protect(bytes, ProtectedSecretEntropy, DataProtectionScope.CurrentUser);
            var unprotectedBytes = ProtectedData.Unprotect(protectedBytes, ProtectedSecretEntropy, DataProtectionScope.CurrentUser);
            return bytes.SequenceEqual(unprotectedBytes);
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    internal static string? UnprotectSettingSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;
        if (!value.StartsWith(ProtectedSecretPrefix, StringComparison.Ordinal))
            return value;

        if (!OperatingSystem.IsWindows())
        {
            Logger.Warn("Failed to decrypt protected settings secret: Windows Data Protection API is unavailable.");
            return null;
        }

        try
        {
            var protectedBytes = Convert.FromBase64String(value[ProtectedSecretPrefix.Length..]);
            var bytes = ProtectedData.Unprotect(protectedBytes, ProtectedSecretEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (FormatException ex)
        {
            Logger.Warn($"Failed to decode protected settings secret: {ex.Message}");
            return null;
        }
        catch (CryptographicException ex)
        {
            Logger.Warn($"Failed to decrypt protected settings secret: {ex.Message}");
            return null;
        }
        catch (NotSupportedException ex)
        {
            Logger.Warn($"Failed to decrypt protected settings secret: {ex.Message}");
            return null;
        }
        catch (ArgumentException ex)
        {
            Logger.Warn($"Failed to decrypt protected settings secret: {ex.Message}");
            return null;
        }
    }

    public string GetEffectiveGatewayUrl()
    {
        if (!UseSshTunnel)
        {
            return GatewayUrl;
        }

        return $"ws://127.0.0.1:{SshTunnelLocalPort}";
    }

    public string? GetLegacyCredentialGatewayUrlOrNull() =>
        HasPersistedGatewayUrl ? GetEffectiveGatewayUrl() : null;
}
