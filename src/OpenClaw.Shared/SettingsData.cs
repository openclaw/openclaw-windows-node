using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenClaw.Shared;

/// <summary>
/// Serializable settings data model. Used for JSON round-trip persistence.
/// </summary>
public record class SettingsData
{
    /// <summary>
    /// Version for settings-file migrations that need to distinguish legacy
    /// serialized defaults from explicit operator choices.
    /// </summary>
    public int SettingsSchemaVersion { get; set; } = 1;

    public string? GatewayUrl { get; set; }
    public bool UseSshTunnel { get; set; } = false;
    public string? SshTunnelUser { get; set; }
    public string? SshTunnelHost { get; set; }
    public int SshTunnelSshPort { get; set; } = 22;
    public int SshTunnelRemotePort { get; set; } = 18789;
    public int SshTunnelLocalPort { get; set; } = 18789;
    public bool AutoStart { get; set; } = true;
    public bool GlobalHotkeyEnabled { get; set; } = true;
    /// <summary>
    /// One-shot gate: set to true after the post-onboarding "first-run" bootstrap
    /// kickoff message has been injected into the chat exactly once. Subsequent
    /// chat-window launches skip injection.
    /// </summary>
    public bool HasInjectedFirstRunBootstrap { get; set; }
    public bool ShowNotifications { get; set; } = true;
    /// <summary>Desktop mascot, enabled by default. Notification text is visible outside the app when enabled.</summary>
    public bool ShowDesktopCompanion { get; set; } = true;
    /// <summary>Show the lobster only while all owned workspace and setup windows are minimized or closed.</summary>
    public bool DesktopCompanionOnlyWhenMinimized { get; set; } = true;
    public int DesktopCompanionScalePercent { get; set; } = DesktopCompanionScale.DefaultPercent;
    public string? NotificationSound { get; set; }
    public bool NotifyHealth { get; set; } = true;
    public bool NotifyUrgent { get; set; } = true;
    public bool NotifyReminder { get; set; } = true;
    public bool NotifyEmail { get; set; } = true;
    public bool NotifyCalendar { get; set; } = true;
    public bool NotifyBuild { get; set; } = true;
    public bool NotifyStock { get; set; } = true;
    public bool NotifyInfo { get; set; } = true;
    /// <summary>
    /// When true (default), inbound device/node pairing requests are surfaced as a focused
    /// approval dialog plus an awareness toast. When false they appear only in the Connections
    /// page "Pending approvals" banner (passive). Auto-approval of the local node is unaffected.
    /// </summary>
    public bool ShowPairingApprovalDialog { get; set; } = true;
    public bool EnableNodeMode { get; set; } = false;
    public bool NodeCanvasEnabled { get; set; } = true;
    public bool NodeScreenEnabled { get; set; } = true;
    public bool NodeCameraEnabled { get; set; } = true;
    public bool ScreenRecordingConsentGiven { get; set; } = false;
    public bool CameraRecordingConsentGiven { get; set; } = false;
    public bool NodeLocationEnabled { get; set; } = true;
    public bool LocationConsentGiven { get; set; } = false;
    /// <summary>
    /// Maximum time (ms) to wait for a human response to a screen/camera/location
    /// capture consent prompt before failing closed (treating the capture as
    /// denied). Protects unattended or non-interactive callers - a local MCP
    /// HTTP client, an automated agent, a hosted test - from hanging forever on
    /// a consent window nobody can answer. Never auto-grants: a timeout always
    /// resolves to denial, the same fail-closed direction Windows' own secure
    /// desktop consent prompts (UAC) take when nobody responds. A real user who
    /// takes longer than this to decide can simply retry; the prompt reappears.
    /// Default 120000ms (2 minutes).
    /// </summary>
    public int CaptureConsentTimeoutMs { get; set; } = 120_000;
    public bool NodeBrowserProxyEnabled { get; set; } = true;

    /// <summary>
    /// Optional override for the browser-control host port the node-side
    /// <c>browser.proxy</c> capability connects to. When null (default) the port is
    /// derived as gateway port + 2 on 127.0.0.1, matching a co-located gateway.
    /// <para><b>Superseded:</b> prefer <c>GatewayRecord.BrowserControlPort</c> (per-gateway),
    /// which is resolved from the active gateway and cannot misroute across a gateway switch.
    /// This global field is preserved for settings-file backward compatibility only.</para>
    /// </summary>
    public int? BrowserControlPort { get; set; }

    /// <summary>
    /// Master switch for the <c>system.run</c> + <c>system.run.prepare</c>
    /// commands. When <c>false</c>, those commands are dropped from the
    /// capability's declared command list (so they don't appear in the
    /// connect handshake or in MCP <c>tools/list</c>) and invocations are
    /// rejected defensively. Per-command exec approvals still apply when
    /// enabled. Default <c>true</c> for backward compatibility — exec has
    /// been part of the Windows node since day one.
    /// </summary>
    public bool NodeSystemRunEnabled { get; set; } = true;
    public bool NodeSttEnabled { get; set; } = false;
    /// <summary>STT language: "auto" for Whisper auto-detect, or a BCP-47 tag like "en-US".</summary>
    public string SttLanguage { get; set; } = "auto";
    /// <summary>Whisper model name: "tiny", "base", or "small".</summary>
    public string SttModelName { get; set; } = "base";
    /// <summary>Seconds of silence before auto-submit in voice chat mode.</summary>
    public float SttSilenceTimeout { get; set; } = 2.5f;
    /// <summary>Opt in to automatic read-aloud of chat responses. Manual Read aloud is independent.</summary>
    public bool VoiceTtsEnabled { get; set; } = false;
    /// <summary>Show tool-call and usage chips inline in the chat timeline.</summary>
    public bool ShowChatToolCalls { get; set; } = true;
    /// <summary>Show supplied assistant reasoning in the chat timeline (web <c>chatShowThinking</c>).</summary>
    public bool ShowChatThinking { get; set; } = true;
    /// <summary>Open ordinary chat web links outside Companion instead of in its Gateway-scoped browser panel.</summary>
    public bool OpenChatLinksExternally { get; set; }
    /// <summary>Opt in to fetching passive previews for links hovered in chat.</summary>
    public bool ShowChatLinkPreviews { get; set; }
    /// <summary>Play audio feedback chimes on listen start/stop.</summary>
    public bool VoiceAudioFeedback { get; set; } = true;
    public bool NodeTtsEnabled { get; set; } = false;
    /// <summary>
    /// Opt-in switch for the <c>local-inference</c> capability
    /// (<c>ollama.models</c> / <c>ollama.chat</c>). When <c>true</c>, any
    /// paired active gateway - local or remote - can invoke the separately
    /// installed Windows Ollama service through this node. Default
    /// <c>false</c>: sharing a locally installed inference service is an
    /// explicit user choice, distinct from the app-managed Local AI gateway
    /// provider (which is unaffected by this setting).
    /// </summary>
    public bool NodeOllamaInferenceEnabled { get; set; } = false;
    /// <summary>Opt-in Companion chat/preview route. Does not change node/MCP TTS.</summary>
    public bool UseGatewayVoice { get; set; } = false;

    public string TtsProvider { get; set; } = OpenClaw.Shared.Capabilities.TtsCapability.KokoroProvider;
    /// <summary>Persisted: whether the Hub's NavigationView pane is expanded
    /// (true) or collapsed/compact (false). Default true.</summary>
    public bool HubNavPaneOpen { get; set; } = true;
    /// <summary>Optional Windows TTS voice id (or display name). Empty = system default.</summary>
    public string? TtsWindowsVoiceId { get; set; }
    /// <summary>
    /// ElevenLabs API key storage slot. When persisted by the Windows tray's
    /// SettingsManager this is an opaque dpapi:-prefixed blob, not plaintext.
    /// </summary>
    public string? TtsElevenLabsApiKey { get; set; }
    public string? TtsElevenLabsModel { get; set; }
    public string? TtsElevenLabsVoiceId { get; set; }
    /// <summary>
    /// MiniMax API key storage slot. When persisted by the Windows tray's
    /// SettingsManager this is an opaque dpapi:-prefixed blob, not plaintext.
    /// </summary>
    public string? TtsMiniMaxApiKey { get; set; }
    public string? TtsMiniMaxModel { get; set; } = "speech-2.8-hd";
    public string? TtsMiniMaxVoiceId { get; set; }
    public string? TtsMiniMaxRegion { get; set; } = "global_en";
    /// <summary>Piper voice identifier, e.g. "en_US-amy-low". Voice file is downloaded on first use.</summary>
    public string TtsPiperVoiceId { get; set; } = "en_US-amy-low";
    /// <summary>Kokoro voice name, e.g. "af_maple". Its voice pack downloads automatically while Kokoro TTS is in use.</summary>
    public string TtsKokoroVoiceId { get; set; } = OpenClaw.Shared.Audio.KokoroModelManager.DefaultVoiceId;
    /// <summary>
    /// Whether the tray downloads the selected Kokoro voice pack in the background. Deleting
    /// the pack in Voice Settings clears it so the pack is not fetched again; Download sets it.
    /// </summary>
    public bool TtsKokoroAutoDownload { get; set; } = true;
    /// <summary>Run the local MCP HTTP server. Independent of EnableNodeMode.</summary>
    public bool EnableMcpServer { get; set; } = false;
    /// <summary>
    /// Automatically self-repair an app-owned local WSL gateway when it becomes unreachable:
    /// probe it and, if the gateway process is down, restart the managed WSL distro, re-arm the
    /// keepalive, and reconnect — without user action. Strictly limited to setup-managed local
    /// WSL gateways (never SSH/remote). Kill switch: set false to disable automatic repair.
    /// </summary>
    public bool EnableManagedLocalGatewayAutoRepair { get; set; } = true;
    /// <summary>
    /// Hostnames the A2UI image renderer is allowed to fetch over HTTPS.
    /// Empty by default — agents can still ship inline data: images. Add hosts
    /// (e.g., "cdn.example.com") via the Settings window.
    /// </summary>
    public List<string>? A2UIImageHosts { get; set; }
    /// <summary>
    /// Local sidebar page pins keyed by saved Gateway id (or "(unconfigured)").
    /// Absent scopes use native defaults; an explicit empty list means no pins.
    /// Holds only canonical page tags; never credentials or user data.
    /// </summary>
    public Dictionary<string, List<string>>? PinnedPagesByGateway { get; set; }
    /// <summary>
    /// Last Home tab the user selected, keyed like <see cref="PinnedPagesByGateway"/>. Values are tab tags
    /// ("home" or "ask-openclaw"); a missing or unknown value opens the Home tab.
    /// </summary>
    public Dictionary<string, string>? HomeTabByGateway { get; set; }
    /// <summary>
    /// Legacy flag (replaced by EnableMcpServer + the EnableNodeMode pair).
    /// Kept for one-time migration on Load; not written on Save.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? McpOnlyMode { get; set; }
    public string? PreferredGatewayId { get; set; }
    public bool HasSeenActivityStreamTip { get; set; } = false;
    public string? SkippedUpdateTag { get; set; }
    public bool NotifyChatResponses { get; set; } = true;
    public bool PreferStructuredCategories { get; set; } = true;
    /// <summary>
    /// When true, Workspace chat hosts the legacy WebView2-based gateway
    /// chat UI instead of the native chat surface.
    /// Default false (native chat). Surfaced as a toggle in SettingsPage's
    /// "User interface" section.
    /// </summary>
    public bool UseLegacyWebChat { get; set; } = false;
    /// <summary>
    /// When false, the tray Sessions page hides clean completed sessions
    /// (currently status <c>done</c> / <c>completed</c>) while keeping failed,
    /// killed, timeout, and aborted runs visible. Default false reduces
    /// completed ACP/subagent clutter for upgraded installs.
    /// </summary>
    public bool ShowCompletedSessions { get; set; } = false;
    public string AppTheme { get; set; } = "System";
    /// <summary>Companion appearance choices; null keeps the Windows default look with Mica.</summary>
    public Themes.AppearanceSettings? Appearance { get; set; }
    public bool? ShowDiagnostics { get; set; }
    /// <summary>
    /// Optional OTLP collector endpoint for diagnostic telemetry.
    /// Null or empty means telemetry is disabled.
    /// </summary>
    public string? OpenTelemetryEndpoint { get; set; }
    /// <summary>
    /// OTLP transport protocol for the configured OpenTelemetry endpoint.
    /// </summary>
    public string OpenTelemetryProtocol { get; set; } = "grpc";
    public List<UserNotificationRule>? UserRules { get; set; }

    // ── MXC sandbox ─────────────────────────────────────────────────────
    /// <summary>
    /// Personal-file scope. Missing legacy values retain only existing selected grants.
    /// Broad scopes are explicit intent, not permission to bypass containment.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public SystemRunFilesystemScope? SystemRunFilesystemScope { get; set; }

    /// <summary>
    /// When sandboxed, allow system.run commands to reach the public internet.
    /// Default false — most shell commands are local-only.
    /// </summary>
    public bool SystemRunAllowOutbound { get; set; } = false;

    /// <summary>
    /// Clipboard access policy inside the sandbox. Default <c>None</c> — the
    /// sandboxed payload cannot see or change the user's clipboard.
    /// </summary>
    public SandboxClipboardMode SandboxClipboard { get; set; } = SandboxClipboardMode.None;

    /// <summary>
    /// Per-folder access grants. Each well-known user folder can be
    /// individually opened to the sandbox in read-only or read-write mode.
    /// Default for all: <c>null</c> (no additional grant beyond the selected scope).
    /// </summary>
    public SandboxFolderAccess? SandboxDocumentsAccess { get; set; }
    public SandboxFolderAccess? SandboxDownloadsAccess { get; set; }

    /// <summary>Legacy staging configuration, preserved for compatibility. New uploads use executor-owned profile storage.</summary>
    public string? SandboxUploadStagingPath { get; set; }
    public long SandboxMaxTransferBytes { get; set; } = FileTransfer.FileLimits.DefaultCreateBytes;
    public SandboxFolderAccess? SandboxDesktopAccess { get; set; }

    /// <summary>
    /// User-picked custom folders to expose to the sandbox.
    /// </summary>
    public List<SandboxCustomFolder>? SandboxCustomFolders { get; set; }

    /// <summary>
    /// Maximum execution time per sandboxed command. Default 30s.
    /// Range enforced in UI: 5_000 .. 300_000 ms.
    /// </summary>
    public int SandboxTimeoutMs { get; set; } = 30_000;

    /// <summary>
    /// Maximum stdout/stderr returned from a sandboxed command. Default 4 MiB.
    /// </summary>
    public long SandboxMaxOutputBytes { get; set; } = 4 * 1024 * 1024;

    // ── (Voice / STT settings consolidated into the block above.) ──

    private static readonly JsonSerializerOptions s_options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, s_options);

    public static SettingsData? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<SettingsData>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
