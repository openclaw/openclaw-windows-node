using System.Collections.Immutable;
using OpenClaw.Shared;
using OpenClaw.Shared.Mxc;
using OpenClawTray.Services;

namespace OpenClawTray.Presentation;

/// <summary>
/// WinUI-free seam over the App-owned settings for presentation code. It exposes an
/// immutable <see cref="SettingsSnapshot"/> for reads, supports field-scoped writes against
/// the live <see cref="SettingsManager"/>, and republishes every persisted save as a typed
/// <see cref="Changed"/> event tagged with the originating writer token when known.
/// </summary>
public interface ISettingsStore : IDisposable
{
    /// <summary>An immutable snapshot of the current settings values used by the settings surfaces.</summary>
    SettingsSnapshot Current { get; }

    /// <summary>Creates an opaque token that identifies one writer instance.</summary>
    SettingsWriteOrigin CreateOrigin();

    /// <summary>
    /// Applies <paramref name="edit"/> to the live settings manager and persists once. The raised
    /// <see cref="Changed"/> event carries <paramref name="origin"/> so the matching caller can
    /// ignore its own notification while other active listeners still refresh.
    /// </summary>
    void Update(SettingsWriteOrigin? origin, Action<ISettingsEditor> edit);

    /// <summary>
    /// Raised after settings are persisted. The event includes the persisted version, a detached
    /// snapshot, and the originating writer token when the save came through this store.
    /// External saves published directly through <see cref="SettingsManager.Save"/> use
    /// <see langword="null"/> origin.
    /// </summary>
    event EventHandler<SettingsChangedEventArgs>? Changed;
}

/// <summary>Opaque per-writer token used to tag change notifications.</summary>
public sealed class SettingsWriteOrigin
{
    internal SettingsWriteOrigin(long id) => Id = id;

    internal long Id { get; }
}

/// <summary>Typed settings-change payload published by <see cref="ISettingsStore"/>.</summary>
public sealed class SettingsChangedEventArgs : EventArgs
{
    public SettingsChangedEventArgs(SettingsWriteOrigin? origin, SettingsSnapshot snapshot)
    {
        Origin = origin;
        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        Version = snapshot.Version;
    }

    public SettingsWriteOrigin? Origin { get; }
    public long Version { get; }
    public SettingsSnapshot Snapshot { get; }
}

/// <summary>
/// Narrow write surface handed to <see cref="ISettingsStore.Update"/>. It exposes only the
/// fields the settings surfaces mutate, so presentation code never touches the concrete
/// settings manager. Grows as more pages adopt the store.
/// </summary>
public interface ISettingsEditor
{
    /// <summary>Compare-and-swap only folder fields; other settings and launch epochs retain their existing owner.</summary>
    void SetSandboxFolders(string expectedFingerprint, SettingsData folders);
    void ApplySystemRunPreset(OpenClaw.Shared.SystemRunAccessPreset preset);
    bool AutoStart { set; }
    bool GlobalHotkeyEnabled { set; }
    bool UseLegacyWebChat { set; }
    bool ShowNotifications { set; }
    bool ShowDesktopCompanion { set; }
    bool DesktopCompanionOnlyWhenMinimized { set; }
    int DesktopCompanionScalePercent { set; }
    string NotificationSound { set; }
    string AppTheme { set; }
    OpenClaw.Shared.Themes.AppearanceSettings Appearance { set; }

    /// <summary>Writes the raw diagnostics override (null clears it back to the computed default).</summary>
    bool? ShowDiagnosticsOverride { set; }

    bool NotifyHealth { set; }
    bool NotifyUrgent { set; }
    bool NotifyReminder { set; }
    bool NotifyEmail { set; }
    bool NotifyCalendar { set; }
    bool NotifyBuild { set; }
    bool NotifyStock { set; }
    bool NotifyInfo { set; }

    bool EnableNodeMode { set; }
    bool EnableMcpServer { set; }
    bool NodeSystemRunEnabled { set; }
    bool NodeBrowserProxyEnabled { set; }
    bool NodeCameraEnabled { set; }
    bool NodeCanvasEnabled { set; }
    bool NodeScreenEnabled { set; }
    bool NodeLocationEnabled { set; }
    bool NodeTtsEnabled { set; }
    bool NodeSttEnabled { set; }
    bool NodeOllamaInferenceEnabled { set; }
    bool EnableManagedLocalGatewayAutoRepair { set; }

    bool ScreenRecordingConsentGiven { set; }
    bool CameraRecordingConsentGiven { set; }
    bool LocationConsentGiven { set; }
    bool VoiceTtsEnabled { set; }
    bool ShowChatToolCalls { set; }
    bool ShowChatThinking { set; }
    bool OpenChatLinksExternally { set; }
    bool ShowChatLinkPreviews { set; }

    /// <summary>
    /// Pins or unpins one page for a saved-Gateway scope, applied to the live persisted list inside the
    /// store update so disjoint edits are never lost. UI-only: never requires a runtime capability reload.
    /// </summary>
    void SetPagePinned(string scopeKey, string tag, bool pinned);

    /// <summary>Remembers the Home tab the user selected for a saved-Gateway scope. UI-only.</summary>
    void SetHomeTab(string? scopeKey, WorkspaceHomeTab tab);
}

/// <summary>
/// Immutable read snapshot of the settings values the settings surfaces display. Mirrors the
/// fields the settings page previously read directly off the settings manager.
/// </summary>
public sealed record SettingsSnapshot
{
    internal static SettingsSnapshot FromData(SettingsData data, long version) => new()
    {
        Version = version,
        SystemRunFilesystemScope = data.SystemRunFilesystemScope,
        SystemRunPolicyFingerprint = MxcRequestBuilder.Fingerprint(data),
        SandboxFolders = SandboxFolderSettings.FromData(data),
        AutoStart = data.AutoStart,
        GlobalHotkeyEnabled = data.GlobalHotkeyEnabled,
        UseLegacyWebChat = data.UseLegacyWebChat,
        ShowNotifications = data.ShowNotifications,
        ShowDesktopCompanion = data.ShowDesktopCompanion,
        DesktopCompanionOnlyWhenMinimized = data.DesktopCompanionOnlyWhenMinimized,
        DesktopCompanionScalePercent = OpenClaw.Shared.DesktopCompanionScale.Normalize(data.DesktopCompanionScalePercent),
        NotificationSound = data.NotificationSound ?? "Default",
        AppTheme = SettingsManager.NormalizeAppTheme(data.AppTheme),
        Appearance = data.Appearance ?? OpenClaw.Shared.Themes.AppearanceSettings.Default,
        ShowDiagnosticsEffective = data.ShowDiagnostics ?? Helpers.DiagnosticsGate.BuildDefault,
        NotifyHealth = data.NotifyHealth,
        NotifyUrgent = data.NotifyUrgent,
        NotifyReminder = data.NotifyReminder,
        NotifyEmail = data.NotifyEmail,
        NotifyCalendar = data.NotifyCalendar,
        NotifyBuild = data.NotifyBuild,
        NotifyStock = data.NotifyStock,
        NotifyInfo = data.NotifyInfo,
        EnableNodeMode = data.EnableNodeMode,
        EnableMcpServer = data.EnableMcpServer,
        NodeSystemRunEnabled = data.NodeSystemRunEnabled,
        NodeBrowserProxyEnabled = data.NodeBrowserProxyEnabled,
        NodeCameraEnabled = data.NodeCameraEnabled,
        NodeCanvasEnabled = data.NodeCanvasEnabled,
        NodeScreenEnabled = data.NodeScreenEnabled,
        NodeLocationEnabled = data.NodeLocationEnabled,
        NodeTtsEnabled = data.NodeTtsEnabled,
        NodeSttEnabled = data.NodeSttEnabled,
        NodeOllamaInferenceEnabled = data.NodeOllamaInferenceEnabled,
        EnableManagedLocalGatewayAutoRepair = data.EnableManagedLocalGatewayAutoRepair,
        SttModelName = data.SttModelName ?? "base",
        TtsProvider = data.TtsProvider ?? "",
        TtsPiperVoiceId = data.TtsPiperVoiceId ?? "",
        TtsElevenLabsApiKey = data.TtsElevenLabsApiKey ?? "",
        TtsElevenLabsVoiceId = data.TtsElevenLabsVoiceId ?? "",
        ScreenRecordingConsentGiven = data.ScreenRecordingConsentGiven,
        CameraRecordingConsentGiven = data.CameraRecordingConsentGiven,
        LocationConsentGiven = data.LocationConsentGiven,
        ShowChatToolCalls = data.ShowChatToolCalls,
        ShowChatThinking = data.ShowChatThinking,
        OpenChatLinksExternally = data.OpenChatLinksExternally,
        ShowChatLinkPreviews = data.ShowChatLinkPreviews,
        PinnedPagesByGateway = data.PinnedPagesByGateway?.ToImmutableDictionary(
            entry => entry.Key, entry => entry.Value.ToImmutableArray(), StringComparer.Ordinal) ??
            ImmutableDictionary<string, ImmutableArray<string>>.Empty,
        HomeTabByGateway = data.HomeTabByGateway?.ToImmutableDictionary(StringComparer.Ordinal) ??
            ImmutableDictionary<string, string>.Empty,
    };

    public OpenClaw.Shared.SystemRunFilesystemScope? SystemRunFilesystemScope { get; init; }
    public string SystemRunPolicyFingerprint { get; init; } = "";
    public SandboxFolderSettings SandboxFolders { get; init; } = new();
    public long Version { get; init; }
    public bool AutoStart { get; init; }
    public bool GlobalHotkeyEnabled { get; init; }
    public bool UseLegacyWebChat { get; init; }
    public bool ShowNotifications { get; init; }
    public bool ShowDesktopCompanion { get; init; }
    public bool DesktopCompanionOnlyWhenMinimized { get; init; } = true;
    public int DesktopCompanionScalePercent { get; init; } = OpenClaw.Shared.DesktopCompanionScale.DefaultPercent;
    public string NotificationSound { get; init; } = "Default";
    public string AppTheme { get; init; } = "System";
    public OpenClaw.Shared.Themes.AppearanceSettings Appearance { get; init; } = OpenClaw.Shared.Themes.AppearanceSettings.Default;

    /// <summary>The effective diagnostics visibility (override applied over the computed default).</summary>
    public bool ShowDiagnosticsEffective { get; init; }

    public bool NotifyHealth { get; init; }
    public bool NotifyUrgent { get; init; }
    public bool NotifyReminder { get; init; }
    public bool NotifyEmail { get; init; }
    public bool NotifyCalendar { get; init; }
    public bool NotifyBuild { get; init; }
    public bool NotifyStock { get; init; }
    public bool NotifyInfo { get; init; }

    public bool EnableNodeMode { get; init; }
    public bool EnableMcpServer { get; init; }
    public bool NodeSystemRunEnabled { get; init; }
    public bool NodeBrowserProxyEnabled { get; init; }
    public bool NodeCameraEnabled { get; init; }
    public bool NodeCanvasEnabled { get; init; }
    public bool NodeScreenEnabled { get; init; }
    public bool NodeLocationEnabled { get; init; }
    public bool NodeTtsEnabled { get; init; }
    public bool NodeSttEnabled { get; init; }
    public bool NodeOllamaInferenceEnabled { get; init; }
    public bool EnableManagedLocalGatewayAutoRepair { get; init; }
    public string SttModelName { get; init; } = "base";
    public string TtsProvider { get; init; } = "";
    public string TtsPiperVoiceId { get; init; } = "";
    public string TtsElevenLabsApiKey { get; init; } = "";
    public string TtsElevenLabsVoiceId { get; init; } = "";

    public bool ScreenRecordingConsentGiven { get; init; }
    public bool CameraRecordingConsentGiven { get; init; }
    public bool LocationConsentGiven { get; init; }

    public bool ShowChatToolCalls { get; init; }
    public bool ShowChatThinking { get; init; } = true;
    public bool OpenChatLinksExternally { get; init; }
    public bool ShowChatLinkPreviews { get; init; }

    /// <summary>Immutable copy of the local sidebar page pins keyed by Gateway scope.</summary>
    public System.Collections.Immutable.ImmutableDictionary<string, System.Collections.Immutable.ImmutableArray<string>> PinnedPagesByGateway { get; init; } =
        System.Collections.Immutable.ImmutableDictionary<string, System.Collections.Immutable.ImmutableArray<string>>.Empty;

    public System.Collections.Immutable.ImmutableArray<string> PinnedPagesFor(string? gatewayId) =>
        PinnedPagesByGateway.TryGetValue(PinnedPages.ScopeKey(gatewayId), out var pins) ? pins : PinnedPages.DefaultPins;

    /// <summary>Last user-selected Home tab keyed by Gateway scope (raw tags; unknown tags read as Home).</summary>
    public ImmutableDictionary<string, string> HomeTabByGateway { get; init; } = ImmutableDictionary<string, string>.Empty;

    public WorkspaceHomeTab HomeTabFor(string? gatewayId) =>
        WorkspaceHomeTabs.Parse(HomeTabByGateway.TryGetValue(PinnedPages.ScopeKey(gatewayId), out var tag) ? tag : null);
}

/// <summary>Immutable folder-only presentation snapshot. ToData returns a detached editing value.</summary>
public sealed record SandboxFolderSettings
{
    public SystemRunFilesystemScope? Scope { get; init; }
    public SandboxFolderAccess? Documents { get; init; }
    public SandboxFolderAccess? Desktop { get; init; }
    public SandboxFolderAccess? Downloads { get; init; }
    public ImmutableArray<(string Path, SandboxFolderAccess Access)> Custom { get; init; } = [];
    internal static SandboxFolderSettings FromData(SettingsData data) => new()
    {
        Scope = data.SystemRunFilesystemScope, Documents = data.SandboxDocumentsAccess,
        Desktop = data.SandboxDesktopAccess, Downloads = data.SandboxDownloadsAccess,
        Custom = (data.SandboxCustomFolders ?? []).Select(folder => (folder.Path, folder.Access)).ToImmutableArray(),
    };
    public SettingsData ToData() => new()
    {
        SystemRunFilesystemScope = Scope, SandboxDocumentsAccess = Documents,
        SandboxDesktopAccess = Desktop, SandboxDownloadsAccess = Downloads,
        SandboxCustomFolders = Custom.Select(folder => new SandboxCustomFolder { Path = folder.Path, Access = folder.Access }).ToList(),
    };
}
