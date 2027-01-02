using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using OpenClaw.SetupEngine.UI;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// Validates that all localization resource files are consistent with en-us.
/// Catches missing/extra keys and broken format placeholders early — before translation PRs land.
/// </summary>
public class LocalizationValidationTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly HashSet<string> LocalizableXamlAttributes = new(StringComparer.Ordinal)
    {
        "Content",
        "Description",
        "Header",
        "Message",
        "PlaceholderText",
        "Text",
        "Title",
    };

    private static readonly HashSet<string> InvariantOrDeferredResourceKeys = new(StringComparer.Ordinal)
    {
        // Usage page symbols: the lower-bound sign, the unavailable-value placeholder and
        // the UTC abbreviation read the same in every supported language.
        "Usage_AtLeastFormat",
        "Usage_EmptyValue",
        "Usage_TimeZone_Utc",
        // Custom model provider API types are protocol product names, and the
        // provider/model ID placeholders are literal identifier examples.
        "DefaultModelPage_CustomApiAnthropic.Content",
        "DefaultModelPage_CustomApiOpenAiResponses.Content",
        "DefaultModelPage_CustomProviderIdField.PlaceholderText",
        "DefaultModelPage_CustomProviderModelsField.PlaceholderText",
        // Updater dependency recovery is seeded in English across every locale.
        // Translate the explanation and manual-release action together after review.
        "Update_Message_Unavailable",
        "Update_ManualDownload",
        // Canonical setup product/transport names, not untranslated prose.
        "Onboarding_V2_NodeMode.Header",
        "Onboarding_V2_NodeModeToggle.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "Onboarding_V2_CliCard.Header",
        "Onboarding_V2_LocalAiReview.Header",
        "Onboarding_V2_LocalAiCard.Header",
        "Onboarding_V2_DetailLocalAi",
        "Onboarding_V2_TailscaleReview.Header",
        "Onboarding_V4_TailscaleDisclosure.Header",
        "Onboarding_V2_TailscaleCard.Header",
        "Onboarding_V2_DetailTailscale",
        "CanvasWindow_TextBlock_31.Text",
        "CanvasWindow_winexWindowEx_2.Title",
        "HubWindow_winexWindowEx_2.Title",
        "TitleText.Text",
        "TokenPromptBox.Header",
        "TokenTextBox.Header",
        "TrayMenuWindow_winexWindowEx_2.Title",
        "Onboarding_Connection_QrButton",
        "Onboarding_Connection_Token",
        "WindowTitle_TrayMenu",
        "WindowTitle_Update",
        // VoiceOverlayWindow window-title key — matches the convention
        // for HubWindow / CanvasWindow / TrayMenuWindow.
        "VoiceOverlayWindow_winexWindowEx_2.Title",
        // Brand name — identical across all locales.
        "ConnectionPage_TopologyTailscale",
        // Board widget content-kind chip: the HTML file-format name.
        "Dashboards_Widget_KindHtml",
        // Canonical product surface name, shared with the existing Dashboard action.
        "ChatDashboardButton.Content",
        // Native engine executable/product name. Keep the exact llama-server
        // spelling in every locale so it matches diagnostics and process names.
        "LocalAiPage_EngineHeading.Text",
        // Product/feature name — "OpenClaw Onboard" is kept identical across
        // all locales (the card's description and button are translated).
        "SettingsPage_OnboardWizard_Header.Text",
        // Technical product term — "Gateway" is kept in English across
        // supported locales per onboarding terminology.
        "DiagnosticsPage_Section_Gateway.Text",
        // Sample IDs / brand identifiers — same across locales.
        "VoiceSettingsPage_ElevenLabsVoiceIdField.PlaceholderText",
        "VoiceSettingsPage_ElevenLabsModelField.PlaceholderText",
        "VoiceSettingsPage_MiniMaxModelField.PlaceholderText",
        // Capability command identifier — should match the wire/API name.
        "NotificationsPage_MetadataSystemRun",
        // Punctuation-only layout format; localized parts are supplied by
        // separate placeholders and should keep the same visual separator.
        "ConfigPage_AccessSummaryFormat",
        // Inbox layout formats: a localized label/title plus a count or state
        // supplied by separate, already localized placeholders.
        "Inbox_TabCountFormat",
        "Inbox_RowAutomationNameFormat",
        // NodesPage detail labels — "Version", "Hardware", and "PATH" are
        // technical loanwords that read the same in every supported locale
        // in this app's audience. Translating them adds no clarity and
        // mixing scripts in a single detail row reads worse than keeping
        // the English label.
        "NodesPage_Label_Version",
        "NodesPage_Label_Hardware",
        "NodesPage_Label_PathEnv",
        // PermissionsPage runtime strings — declared in resw for localization
        // pipeline coverage but seeded English-only across all locales until
        // translations land. Fetched at runtime via LocalizationHelper.
        "PermissionsPage_FeaturesDescription_Enabled",
        "PermissionsPage_FeaturesDescription_Disabled",
        "PermissionsPage_Cap_Browser_Label",
        "PermissionsPage_Cap_Browser_Description",
        "PermissionsPage_Cap_Camera_Label",
        "PermissionsPage_Cap_Camera_Description",
        "PermissionsPage_Cap_Canvas_Label",
        "PermissionsPage_Cap_Canvas_Description",
        "PermissionsPage_Cap_Screen_Label",
        "PermissionsPage_Cap_Screen_Description",
        "PermissionsPage_Cap_Location_Label",
        "PermissionsPage_Cap_Location_Description",
        "PermissionsPage_Cap_Tts_Label",
        "PermissionsPage_Cap_Tts_Description",
        "PermissionsPage_Cap_Stt_Label",
        "PermissionsPage_Cap_Stt_Description",
        "PermissionsPage_Cap_Ollama_Label",
        "PermissionsPage_Cap_Ollama_Description",
        "PermissionsPage_Cap_SystemRun_Label",
        "PermissionsPage_Cap_SystemRun_Description",
        "PermissionsPage_NodeStatus_Disabled",
        // Gateway info row labels remain seeded in English across locales until
        // the next translation pass; they are still present everywhere so
        // resource-key parity remains strict.
        "SettingsPage_GatewayInfoLabel_Version.Text",
        "SettingsPage_GatewayInfoLabel_Protocol.Text",
        "SettingsPage_GatewayInfoLabel_AuthMode.Text",
        "SettingsPage_GatewayInfoLabel_Uptime.Text",
        "PermissionsPage_NodeStatus_DisabledDetails",
        "PermissionsPage_NodeStatus_Active",
        "PermissionsPage_NodeStatus_ActiveDetailsFormat",
        "PermissionsPage_NodeStatus_NoCapabilities",
        "PermissionsPage_NodeStatus_NotConnected",
        "PermissionsPage_NodeStatus_NotConnectedDetails",
        "PermissionsPage_McpStatus_TokenReady",
        "PermissionsPage_McpStatus_TokenPending",
        "PermissionsPage_McpStatus_TokenCopied",
        "PermissionsPage_McpStatus_TokenNotFound",
        "PermissionsPage_McpStatus_UrlCopied",
        "PermissionsPage_RulesCount_None",
        "PermissionsPage_RulesCount_One",
        "PermissionsPage_RulesCount_ManyFormat",
        "PermissionsPage_Allowlist_NoConfig",
        "PermissionsPage_Allowlist_NoCommands",
        "PermissionsPage_Allowlist_ParseFailed",
        "PermissionsPage_McpStatus_TokenReadFailedFormat",
        // Session key display formatter: "{agent} / {slot}" intentionally
        // uses an invariant separator while the surrounding notification copy
        // and common labels ("Main chat") are localized.
        "AppNotification_ExecApprovalPending_AgentSlotLabelFormat",
        // Chat runtime warning seeded English-only until translations land.
        "Chat_Composer_Placeholder_IncompatibleGateway",
        // InstancesPage / ConnectionPage new strings — seeded English across
        // all locales until translations land. Same precedent as the
        // PermissionsPage runtime keys above. The Manage expander body reuses
        // the existing NodesPage_* resource keys (Rename, Forget, Version,
        // Hardware, etc.) which already have full translations.
        "InstancesPage_Title.Text",
        "InstancesPage_Subtitle.Text",
        "InstancesPage_RefreshLabel.Text",
        "InstancesPage_ConnectionWarning.Title",
        "InstancesPage_ConnectionWarning.Message",
        "InstancesPage_EmptyTitle.Text",
        "InstancesPage_Status_Active",
        "InstancesPage_Status_Idle",
        "InstancesPage_Status_Inactive",
        "InstancesPage_Status_Disconnected",
        "InstancesPage_StatusTooltip_Active_Format",
        "InstancesPage_StatusTooltip_Idle_Format",
        "InstancesPage_StatusTooltip_Inactive_Format",
        "InstancesPage_StatusTooltip_Disconnected",
        "InstancesPage_Role_AccessibilityFormat",
        "InstanceManage_CopyNodeId_AccessibilityName",
        "InstancesPage_Reason_Self",
        "InstancesPage_Reason_Connect",
        "InstancesPage_Reason_Disconnect",
        "InstancesPage_Reason_NodeConnect",
        "InstancesPage_Reason_NodeDisconnect",
        "InstancesPage_Reason_Launch",
        "InstancesPage_Reason_Heartbeat",
        "InstancesPage_Reason_Refresh",
        "InstancesPage_Reason_Resync",
        "InstancesPage_ContextMenu_CopyDebug",
        "InstancesPage_CapabilitiesCount_Format",
        "InstancesPage_CommandsCount_Format",
        "InstancesPage_Presence_AccessibilityFormat",
        "InstancesPage_UpdateReason_Tooltip_Format",
        "InstancesPage_UpdateReason_Tooltip_NoReason",
        "ConnectionPage_NodePairing_Title.Text",
        "ConnectionPage_NodePairing_Subtitle.Text",
        "ConnectionPage_CopyTrustApproval.Content",
        "ConnectionPage_NodeApprovalRequired",
        "ConnectionPage_NodeReapprovalRequired",
        "ConnectionPage_NodeBodyApprovalRequired",
        "ConnectionPage_NodeBodyReapprovalRequired",
        "ConnectionPage_NodeTrustApprovalHelp",
        "ConnectionPage_NodeTrustDiscoveryHelp",
        "ConnectionPage_NodeReconnectAfterApproval",
        "ConnectionPage_NodeSurfaceNone",
        "ConnectionPage_NodeEffectiveCapabilities",
        "ConnectionPage_NodeEffectiveCommands",
        "ConnectionPage_NodeEffectivePermissions",
        "ConnectionPage_NodePendingDeclaredCapabilities",
        "ConnectionPage_NodePendingDeclaredCommands",
        "ConnectionPage_NodePendingDeclaredPermissions",
        // Node-card capability pills and technical-details disclosure — seeded
        // English-only across all 5 locales using the deferred-translation pattern.
        "ConnectionPage_NodeTechnicalDetails.Text",
        "ConnectionPage_NodePillState_Active",
        "ConnectionPage_NodePillState_Pending",
        "ConnectionPage_NodePillState_NeedsGatewayToken",
        "ConnectionPage_NodePillState_Off",
        "ConnectionPage_NodeCap_Device",
        "ConnectionPage_NodeCap_System",
        "ConnectionStatusWindow.Title",
        // Hard-coded XAML strings resolved by issue #491 — seeded English-only across
        // all 5 locales using the deferred-translation pattern. Translations are a
        // follow-up tracked separately. Same precedent as the PermissionsPage and
        // InstancesPage runtime keys above.
        "ConnectionPage_GatewayURL.PlaceholderText",
        "ConnectionPage_SSHHost.PlaceholderText",
        "ConnectionPage_SSHUser.PlaceholderText",
        "ConnectionStatusWindow_SSHHost.PlaceholderText",
        "ConnectionStatusWindow_SSHUser.PlaceholderText",
        "ConnectionStatusWindow_WsLocalhost18790.PlaceholderText",
        "ConnectionStatusWindow_WsLocalhost18790.Text",
        // ConfigPage runtime reconnect dialog strings — seeded English-only
        // across all locales until translations land. Fetched at runtime via
        // LocalizationHelper and follows the deferred-translation pattern used
        // by other recently added runtime strings above.
        "ConfigPage_ReconnectDialogAccepted",
        "ConfigPage_ReconnectDialogBody",
        "ConfigPage_ReconnectDialogTitle",
        "ConfigPage_ReconnectDialogWaiting",
        "SandboxPage_16MiB.Content",
        "SandboxPage_1MiB.Content",
        "SandboxPage_64MiB.Content",
        "SandboxPage_SystemRun.Text",
        // Canonical product surface name, unchanged across locales.
        "SandboxPage_Title.Text",
        "SandboxPage_OneDrive.Text",
        // CronPage / InfoBar / HubWindow nav / CommandCenter runtime strings —
        // seeded English-only across all 5 locales using the deferred-translation
        // pattern. Fetched at runtime via LocalizationHelper. Same precedent as
        // the PermissionsPage / InstancesPage / SessionsPage runtime keys above.
        "ConfigPage_CheckingConfigPermissions",
        "ConfigPage_ConfigUnavailable",
        "ConfigPage_ConfigIsReadOnly",
        // ConnectionPage gateway terminal controls — surfaced after PR #597
        // landed in master. Seeded English-only across all 5 locales using the
        // same deferred-translation pattern as the CronPage entries above.
        // The Description_Format key takes the WSL
        // distro name as {0} and is formatted in ConnectionPage.xaml.cs.
        "ConnectionPage_GatewayHostControlsDescription_Format",
        // GatewayHostAccess plan strings (terminal label / tooltip / disabled
        // reasons). Resolved in the classifier via LocalizationHelper so the
        // OpenTerminal button and any consumers of DisabledReason show
        // localized text.
        "GatewayHostAccess_OpenTerminalLabel",
        "GatewayHostAccess_OpenSshTerminalLabel",
        "GatewayHostAccess_OpenTerminalInWslTooltip_Format",
        "GatewayHostAccess_OpenSshTerminalTooltip_Format",
        "GatewayHostAccess_NoTerminalAccess",
        "GatewayHostAccess_NoWslOrSshDisabled",
        "Command_GoToConnection_Title",
        "Command_GoToConnection_Subtitle",
        "Command_GoToChat_Title",
        "Command_GoToChat_Subtitle",
        "Command_GoToSessions_Title",
        "Command_GoToSessions_Subtitle",
        "Command_GoToCron_Title",
        "Command_GoToCron_Subtitle",
        "Command_GoToWorkspace_Title",
        "Command_GoToWorkspace_Subtitle",
        "Command_GoToChannels_Title",
        "Command_GoToChannels_Subtitle",
        "Command_GoToConfig_Title",
        "Command_GoToConfig_Subtitle",
        "Command_GoToUsage_Title",
        "Command_GoToUsage_Subtitle",
        "Command_GoToPermissions_Title",
        "Command_GoToPermissions_Subtitle",
        "Command_GoToSettings_Title",
        "Command_GoToSettings_Subtitle",
        "Command_GoToDiagnostics_Title",
        "Command_GoToDiagnostics_Subtitle",
        "Command_OpenDashboard_Title",
        "Command_OpenDashboard_Subtitle",
        "Command_ToggleNodeMode_Title",
        "Command_ToggleCamera_Title",
        "Command_ToggleCanvas_Title",
        "Command_ToggleScreenCapture_Title",
        "Command_ToggleBrowserControl_Title",
        "Command_Subtitle_CurrentlyOn",
        "Command_Subtitle_CurrentlyOff",
        "CommandCenter_AuthFailed",
        "CommandCenter_NodePendingApproval",
        "CommandCenter_GatewayConnectionError",
        "CommandCenter_GatewayNotConnected",
        "CommandCenter_GatewayHealthStale",
        "CommandCenter_NoChannelsReported",
        "CommandCenter_WaitingForGatewayHealth",
        "CommandCenter_NoChannelsRunning",
        "CommandCenter_NoNodesReported",
        "CommandCenter_UsageCostsMissing",
        "CommandCenter_BrowserProxyAuthMayNeed",
        "CommandCenter_SshTunnelPortNotListening",
        "CommandCenter_NoLocalGatewayListener",
        "CommandCenter_BrowserProxySshForwardNotListening",
        "CommandCenter_BrowserProxyHostNotDetected",
        // WorkspacePage session file rail strings — seeded English across all
        // locales until translations land. Same deferred-translation precedent
        // as the InstancesPage / ConnectionPage runtime keys above.
        "WorkspacePage_SearchBox.PlaceholderText",
        "WorkspacePage_ParentFolderButton.Content",
        "WorkspacePage_OpenConnectionSettings.Content",
        "WorkspacePage_NoSearchResults.Text",
        "WorkspacePage_NoFolderResults",
        "WorkspacePage_LoadErrorMessage",
        "WorkspacePage_UnsupportedMessage",
        "WorkspacePage_Badge_Missing",
        "WorkspacePage_Badge_Edited",
        "WorkspacePage_Badge_Read",
        "WorkspacePage_FolderNote",
        "WorkspacePage_FileUnavailable",
        "WorkspacePage_BrowserOnlyFileNote",
        "WorkspacePage_OpenFolder",
        "WorkspacePage_CopyPath",
        "WorkspacePage_CopyPathFailed",
        "WorkspacePage_FileType_File",
        "WorkspacePage_FileType_Folder",
        "WorkspacePage_RootFolder",
        "WorkspacePage_SearchResultsPath",
        "WorkspacePage_BrowserTruncated",
        // "GB" is an internationally recognized SI byte-size abbreviation kept identical
        // across every supported locale (matches how NodesPage_Label_* technical loanwords
        // above are handled); only the surrounding sentence is translated per locale.
        "LocalAi_Reason_GigabytesFormat",
    };

    private static readonly HashSet<string> EnUsOnlyFallbackResourceKeys = new(StringComparer.Ordinal);

    private static readonly string[] RequiredRuntimeOnboardingKeys =
    [
        "Onboarding_Ready_Node_ScreenCapture",
        "Onboarding_Ready_Node_ScreenCapture_Sub",
        "Onboarding_Ready_Node_Camera",
        "Onboarding_Ready_Node_Camera_Sub",
        "Onboarding_Ready_Node_SystemCmd",
        "Onboarding_Ready_Node_SystemCmd_Sub",
        "Onboarding_Ready_Node_Canvas",
        "Onboarding_Ready_Node_Canvas_Sub",
        "Onboarding_Ready_Node_Notify",
        "Onboarding_Ready_Node_Notify_Sub",
    ];

    private static readonly string[] RequiredLocalizedAccessibilityKeys =
    [
        "SandboxPage_UnavailablePrimaryButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "SandboxPage_PresetLockedButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "SandboxPage_PresetBalancedButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "SandboxPage_PresetPermissiveButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "SettingsPage_NotificationSoundComboBox.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "VoiceSettingsPage_LanguageCombo.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "HubWindow_MainNavigation.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
    ];

    private static readonly IReadOnlyDictionary<char, byte> Windows1252Bytes = BuildWindows1252ByteMap();

    private static readonly IReadOnlyDictionary<char, byte> CodePage437Bytes = BuildCodePage437ByteMap();

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static string GetStringsDirectory() =>
        Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Strings");

    private static Dictionary<string, string> LoadResw(string path)
    {
        var doc = XDocument.Load(path);
        return doc.Descendants("data")
            .ToDictionary(
                e => e.Attribute("name")!.Value,
                e => e.Element("value")?.Value ?? string.Empty);
    }

    private static Dictionary<char, byte> BuildWindows1252ByteMap()
    {
        var map = Enumerable.Range(0, 256)
            .ToDictionary(i => (char)i, i => (byte)i);

        map['€'] = 0x80;
        map['‚'] = 0x82;
        map['ƒ'] = 0x83;
        map['„'] = 0x84;
        map['…'] = 0x85;
        map['†'] = 0x86;
        map['‡'] = 0x87;
        map['ˆ'] = 0x88;
        map['‰'] = 0x89;
        map['Š'] = 0x8A;
        map['‹'] = 0x8B;
        map['Œ'] = 0x8C;
        map['Ž'] = 0x8E;
        map['‘'] = 0x91;
        map['’'] = 0x92;
        map['“'] = 0x93;
        map['”'] = 0x94;
        map['•'] = 0x95;
        map['–'] = 0x96;
        map['—'] = 0x97;
        map['˜'] = 0x98;
        map['™'] = 0x99;
        map['š'] = 0x9A;
        map['›'] = 0x9B;
        map['œ'] = 0x9C;
        map['ž'] = 0x9E;
        map['Ÿ'] = 0x9F;

        return map;
    }

    private static Dictionary<char, byte> BuildCodePage437ByteMap()
    {
        var map = Enumerable.Range(0, 128)
            .ToDictionary(i => (char)i, i => (byte)i);

        const string high =
            "ÇüéâäàåçêëèïîìÄÅ" +
            "ÉæÆôöòûùÿÖÜ¢£¥₧ƒ" +
            "áíóúñÑªº¿⌐¬½¼¡«»" +
            "░▒▓│┤╡╢╖╕╣║╗╝╜╛┐" +
            "└┴┬├─┼╞╟╚╔╩╦╠═╬╧" +
            "╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀" +
            "αßΓπΣσµτΦΘΩδ∞φε∩" +
            "≡±≥≤⌠⌡÷≈°∙·√ⁿ²■ ";

        for (var i = 0; i < high.Length; i++)
            map[high[i]] = (byte)(i + 128);

        return map;
    }

    private static bool TryDecodeKnownMojibake(string value, out string decoded)
    {
        return TryDecodeMojibake(value, Windows1252Bytes, out decoded)
            || TryDecodeMojibake(value, CodePage437Bytes, out decoded);
    }

    private static bool TryDecodeMojibake(
        string value,
        IReadOnlyDictionary<char, byte> byteMap,
        out string decoded)
    {
        decoded = string.Empty;

        for (var start = 0; start < value.Length; start++)
        {
            if (!byteMap.ContainsKey(value[start]))
                continue;

            var runEnd = start;
            while (runEnd < value.Length && byteMap.ContainsKey(value[runEnd]))
                runEnd++;

            for (var length = runEnd - start; length >= 2; length--)
            {
                for (var offset = start; offset <= runEnd - length; offset++)
                {
                    var candidate = value.Substring(offset, length);
                    if (TryDecodeMojibakeRun(candidate, byteMap, out decoded))
                        return true;
                }
            }

            start = runEnd;
        }

        return false;
    }

    private static bool TryDecodeMojibakeRun(
        string value,
        IReadOnlyDictionary<char, byte> byteMap,
        out string decoded)
    {
        decoded = string.Empty;

        if (!value.Any(c => c > 0x7F))
            return false;

        var bytes = new byte[value.Length];
        for (var i = 0; i < value.Length; i++)
            bytes[i] = byteMap[value[i]];

        try
        {
            decoded = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        return !string.Equals(decoded, value, StringComparison.Ordinal) && IsPlausibleDecodedMojibake(decoded);
    }

    private static bool IsPlausibleDecodedMojibake(string decoded) =>
        decoded.Any(char.IsLetter) &&
        decoded.All(c =>
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            return category != UnicodeCategory.Control &&
                   category != UnicodeCategory.Format &&
                   category != UnicodeCategory.NonSpacingMark &&
                   category != UnicodeCategory.SpacingCombiningMark &&
                   category != UnicodeCategory.EnclosingMark;
        });

    private static bool IsNonLocalizableXamlValue(string value) =>
        string.IsNullOrWhiteSpace(value) ||
        !Regex.IsMatch(value, @"\p{L}", RegexOptions.CultureInvariant) ||
        value.StartsWith("{Binding", StringComparison.Ordinal) ||
        value.StartsWith("{x:Bind", StringComparison.Ordinal) ||
        value.StartsWith("{StaticResource", StringComparison.Ordinal) ||
        value.StartsWith("{ThemeResource", StringComparison.Ordinal) ||
        value.StartsWith("{TemplateBinding", StringComparison.Ordinal) ||
        value.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static List<string> GetNonEnglishLocaleDirectories(string stringsDir) =>
        Directory.GetDirectories(stringsDir)
            .Where(d => !string.Equals(Path.GetFileName(d), "en-us", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

    private static bool IsInvariantValue(string value) =>
        string.IsNullOrWhiteSpace(value) ||
        Regex.IsMatch(value, @"^\d+(\.\d+)?[Kk]?$", RegexOptions.CultureInvariant) ||
        Regex.IsMatch(value, @"^(v\d|[A-Z0-9._%+-]+://|~?/|\.NET|WinUI|WinAppSDK|OpenClaw$|GitHub|MCP|JSON|API|HTTP|HTTPS|SSH|TLS|WebView2|OAuth|QR$|Cron$|main$|user$|machine-name$)", RegexOptions.CultureInvariant) ||
        value.Contains("openclaw://", StringComparison.Ordinal) ||
        value.Contains("github.com", StringComparison.Ordinal) ||
        value.Contains("openclaw.ai", StringComparison.Ordinal) ||
        value.Contains("localhost", StringComparison.Ordinal) ||
        value.Contains("ws://", StringComparison.Ordinal) ||
        value.Contains("wss://", StringComparison.Ordinal) ||
        value.Contains("http://", StringComparison.Ordinal) ||
        value.Contains("https://", StringComparison.Ordinal) ||
        value.Contains("~/", StringComparison.Ordinal);

    [Fact]
    public void ConnectionTopologyExplanation_UsesTheDisplayedLabelsInEveryLocale()
    {
        foreach (var localeDir in Directory.GetDirectories(GetStringsDirectory()))
        {
            var resources = LoadResw(Path.Combine(localeDir, "Resources.resw"));
            var labels = new[]
            {
                resources["ConnectionPage_TopologyLocal"],
                resources["ConnectionPage_TopologyLAN"],
                resources["ConnectionPage_TopologyRemote"],
            };
            var tooltip = string.Format(CultureInfo.InvariantCulture,
                resources["ConnectionPage_TopologyTooltip"], labels[0], labels[1], labels[2]);

            Assert.All(labels, label => Assert.Contains(label, tooltip, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void MojibakeDetector_FindsWindows1252Substrings()
    {
        Assert.True(TryDecodeKnownMojibake("连接状态 è¿ž 👍", out var decoded));
        Assert.Contains("连", decoded, StringComparison.Ordinal);
    }

    [Fact]
    public void MojibakeDetector_FindsCodePage437Substrings()
    {
        Assert.True(TryDecodeKnownMojibake("SSH ΘÜºΘüô", out var decoded));
        Assert.Contains("隧道", decoded, StringComparison.Ordinal);
    }

    [Fact]
    public void MojibakeDetector_AllowsLegitimateUnicode()
    {
        Assert.False(TryDecodeKnownMojibake("连接状态 Café 👍", out _));
    }

    /// <summary>
    /// Keys whose value is a Latin-script loanword (e.g. "OK") that reads
    /// natively in English/French/Dutch but should still be translated for
    /// non-Latin scripts (zh-CN, zh-TW). For these keys the test permits
    /// fr-fr and nl-nl to be identical to en-us while zh-cn and zh-tw differ —
    /// the "all-or-nothing" rule does not apply.
    /// </summary>
    private static readonly HashSet<string> LatinScriptInvariantResourceKeys = new(StringComparer.Ordinal)
    {
        "Update_OK",
        "Onboarding_IncompleteSetup_Close",
        "ChatPage_OK",
        "ConnectionPage_ViaSSH",
    };

    // Locales whose translations are allowed to remain identical to en-us
    // for keys in LatinScriptInvariantResourceKeys (e.g. "OK"). The check in
    // Resources_AreTranslatedAllOrNoneAcrossNonEnglishLocales requires the
    // set of locales sharing the en-us value to *exactly* equal this set.
    //
    // Pitfall: adding a new Latin-script locale (say de-de) that also uses
    // "OK" verbatim will break that test unless de-de is added here too. If
    // you add such a locale, update this set; if you add a non-Latin-script
    // locale, do nothing.
    private static readonly HashSet<string> LatinScriptLocales = new(StringComparer.OrdinalIgnoreCase)
    {
        "fr-fr",
        "it-it",
        "nl-nl",
        "pt-br",
    };

    /// <summary>
    /// Automations values that are correctly spelled the same as English in some locales:
    /// unit abbreviations, format-only strings and loanwords such as Agent, Prompt or Webhook.
    /// Each entry lists exactly the locales that keep the English value.
    /// </summary>
    private static readonly Dictionary<string, string[]> AutomationsIdenticalLocales = new(StringComparer.Ordinal)
    {
        ["Automations_AgentScope"] = ["nl-nl"],
        ["Automations_DeliveryMode_Webhook"] = ["fr-fr", "pt-br", "zh-cn", "zh-tw"],
        ["Automations_Duration_Hours"] = ["fr-fr", "pt-br"],
        ["Automations_Duration_Milliseconds"] = ["fr-fr", "nl-nl", "pt-br"],
        ["Automations_Duration_Minutes"] = ["fr-fr", "nl-nl", "pt-br"],
        ["Automations_Duration_Seconds"] = ["fr-fr", "nl-nl", "pt-br"],
        ["Automations_Field_Agent"] = ["fr-fr", "nl-nl"],
        ["Automations_Field_DeliveryMode"] = ["fr-fr"],
        ["Automations_Field_Destination"] = ["fr-fr"],
        ["Automations_Field_Expression"] = ["fr-fr"],
        ["Automations_Field_Model"] = ["nl-nl"],
        ["Automations_Field_Options"] = ["fr-fr"],
        ["Automations_Field_Payload"] = ["nl-nl"],
        ["Automations_Field_Prompt"] = ["nl-nl", "pt-br"],
        ["Automations_Field_RunDate"] = ["fr-fr"],
        ["Automations_Field_WebhookUrl"] = ["zh-cn", "zh-tw"],
        ["Automations_Kind_Every"] = ["nl-nl"],
        ["Automations_Notice_JobMessage"] = ["nl-nl", "pt-br"],
        ["Automations_Payload_Script"] = ["fr-fr", "nl-nl", "pt-br"],
        ["Automations_Relative_Days"] = ["nl-nl", "pt-br"],
        ["Automations_Relative_Hours"] = ["fr-fr", "pt-br"],
        ["Automations_Relative_Minutes"] = ["fr-fr", "nl-nl", "pt-br"],
        ["Automations_Review_SummaryEnd"] = ["fr-fr", "nl-nl", "pt-br"],
        ["Automations_Review_SummaryJoin"] = ["fr-fr", "nl-nl", "pt-br"],
        ["Automations_Schedule_WithTimezone"] = ["fr-fr", "nl-nl", "pt-br", "zh-tw"],
        ["Automations_Session_Named"] = ["fr-fr"],
        ["Automations_State_Active"] = ["fr-fr"],
        ["Automations_Unit_Minutes"] = ["fr-fr"],
    };

    /// <summary>
    /// Keys whose Italian value is correctly identical to English: technical loanwords in everyday
    /// Italian UI use (Chat, Gateway, Sandbox, Token, Dashboard, Desktop, File, Privacy, Online...),
    /// compact units and format-only strings. it-it is added to the locales allowed to keep the
    /// English value for these keys.
    /// </summary>
    private static readonly HashSet<string> ItalianIdenticalResourceKeys = new(StringComparer.Ordinal)
    {
        "A2UI_CanvasTitle",
        "AppNotification_ExecApprovalPending_UnknownChatLabel",
        "AskOpenClaw_No",
        "Automations_DeliveryMode_Webhook",
        "Automations_Duration_Hours",
        "Automations_Duration_Milliseconds",
        "Automations_Duration_Minutes",
        "Automations_Duration_Seconds",
        "Automations_Field_Payload",
        "Automations_Field_Prompt",
        "Automations_Notice_JobMessage",
        "Automations_Payload_Script",
        "Automations_Relative_Hours",
        "Automations_Relative_Minutes",
        "Automations_Review_SummaryEnd",
        "Automations_Review_SummaryJoin",
        "Automations_Schedule_WithTimezone",
        "ChatPageHomeToolTip.Content",
        "Chat_AssistantMedia_Audio",
        "Chat_AssistantMedia_File",
        "Chat_AssistantMedia_Video",
        "Chat_Browser_Title",
        "Chat_ContextUsage_Input",
        "Chat_ContextUsage_Output",
        "Chat_Panel_Dashboard",
        "Chat_Panel_File",
        "Chat_Placement_Offline",
        "Chat_Run_ElapsedHours",
        "Chat_Run_ElapsedMinutes",
        "Chat_Run_ElapsedSeconds",
        "Chat_SessionDetails_Branch",
        "Chat_SessionDetails_Repository",
        "ConfigPage_EditorLabel.Text",
        "ConfigPage_StatusValidationErrorMessageFormat",
        "ConfigPage_TabViewItem_34.Text",
        "ConnectionPage_AuthModeBootstrap",
        "ConnectionPage_ClientSingular",
        "ConnectionPage_PreviewGateway",
        "ConnectionPage_PreviewToken",
        "ConnectionPage_TopologyLAN",
        "ConnectionStatusWindow_SharedGatewayToken.Header",
        "Dashboards_Progress_StepAccessibleFormat",
        "Dashboards_Widget_KindPlugin",
        "DebugPage_StatusGatewayFormat",
        "DebugPage_TextBlock_8.Text",
        "HubWindow_NavigationViewItemHeader_87.Content",
        "HubWindow_NavigationViewItem_79.Content",
        "HubWindow_NavigationViewItem_82.Content",
        "HubWindow_NavigationViewItem_Sandbox.Content",
        "Inbox_AgeHoursFormat",
        "Inbox_AgeMinutesFormat",
        "Inbox_ApprovalHostGateway",
        "Inbox_ApprovalHostSandbox",
        "LocalAiPage_EndpointLabel.Text",
        "Migration_StoreNo",
        "NotificationsPage_MetadataGateway",
        "NotificationsPage_MetadataSandbox",
        "Onboarding_Steps_ItemName",
        "PermissionsPage_McpEndpointLabel.Text",
        "SandboxPage_Desktop.Text",
        "Search_Dashboard",
        "Search_Group_Dashboard",
        "SessionSubtitle_Account",
        "SessionTitle_Heartbeat",
        "SessionTitle_ThreadGeneric",
        "SessionsHub_KindThread",
        "SessionsHub_WorktreeBranch",
        "SessionsHub_WorktreeColRepo",
        "SessionsHub_WorktreeOwnerWorkboard",
        "SettingsMcpEndpointLabel.Text",
        "SettingsPage_AppInfoDashboard.Content",
        "SettingsPage_AppInfoLabel_Runtime.Text",
        "SettingsPage_AppInfoLabel_Windows.Text",
        "SettingsPage_Chat.Text",
        "SettingsPage_Privacy.Text",
        "SettingsPrivacyHeader.Text",
        "SettingsShell_BackToAppKeyHint",
        "SettingsTokenTextBox.Header",
        "Settings_PrivacyHeader",
        "Systems_Age_Hours",
        "Systems_Age_Minutes",
        "Systems_Age_Seconds",
        "Systems_Capability_Browser",
        "Systems_Capability_Canvas",
        "Systems_Desktop",
        "Systems_Duration_Minutes",
        "Systems_Field_Hardware",
        "Systems_Kind_Worker",
        "Systems_Number_0",
        "Systems_Status_Offline",
        "Systems_Status_Online",
        "UrlApproval_HostFormat",
        "Usage_Detail_InputOutput",
        "Usage_Providers_CreditsFormat",
        "Usage_RangeCaptionFormat",
        "WindowTitle_Canvas",
        "WorkspaceShell_Home",
    };

    private static bool IsInvariantOrDeferred(string key, string value) =>
        InvariantOrDeferredResourceKeys.Contains(key)
        || IsInvariantValue(value)
        || key.StartsWith("DiagnosticsPage_", StringComparison.Ordinal)
        || key.StartsWith("SettingsRow_", StringComparison.Ordinal)
        // Approved Workspace copy is seeded consistently in English while
        // locale review is pending, matching the existing deferred-copy policy.
        || key.StartsWith("WorkspaceShell_", StringComparison.Ordinal)
        // Title-bar status pill strings. Seeded English-only across all five
        // .resw files using the deferred-translation pattern; translations
        // land in a follow-up.
        || key.StartsWith("HubWindow_StatusFlyout_", StringComparison.Ordinal)
        || key.StartsWith("HubWindow_StatusPill_", StringComparison.Ordinal)
        || key.StartsWith("HubWindow_Pill_", StringComparison.Ordinal)
        || key.StartsWith("HubWindow_Role_", StringComparison.Ordinal)
        || key.StartsWith("HubWindow_Bell_", StringComparison.Ordinal)
        // V2 onboarding redesign strings (V2_*) are intentionally English-only at first
        // ship. They live in V2Strings.DefaultEnUs and the cutover seeded them into all
        // five .resw files with English values. Translations land in a follow-up.
        || key.StartsWith("V2_", StringComparison.Ordinal);

    [Fact]
    public void AllLocales_HaveExactlySameKeysAsEnUs()
    {
        var stringsDir = GetStringsDirectory();
        var referencePath = Path.Combine(stringsDir, "en-us", "Resources.resw");
        Assert.True(File.Exists(referencePath), $"Reference file not found: {referencePath}");

        var referenceKeys = LoadResw(referencePath).Keys
            .Except(EnUsOnlyFallbackResourceKeys)
            .ToHashSet(StringComparer.Ordinal);

        var localeDirs = GetNonEnglishLocaleDirectories(stringsDir);

        Assert.NotEmpty(localeDirs);

        foreach (var localeDir in localeDirs)
        {
            var locale = Path.GetFileName(localeDir);
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            Assert.True(File.Exists(reswPath), $"Expected Resources.resw for locale '{locale}'.");

            var localeKeys = LoadResw(reswPath).Keys.ToHashSet(StringComparer.Ordinal);

            var missing = referenceKeys.Except(localeKeys).OrderBy(k => k).ToList();
            var extra = localeKeys
                .Except(referenceKeys)
                .Except(EnUsOnlyFallbackResourceKeys)
                .OrderBy(k => k)
                .ToList();

            Assert.True(missing.Count == 0,
                $"Locale '{locale}' is missing {missing.Count} key(s): {string.Join(", ", missing.Take(10))}");
            Assert.True(extra.Count == 0,
                $"Locale '{locale}' has {extra.Count} unexpected key(s): {string.Join(", ", extra.Take(10))}");
        }
    }

    [Theory]
    [InlineData("en-us", "requires a compatible NVIDIA GPU and driver", "are not supported by this setup", "If this computer also has an NVIDIA GPU")]
    [InlineData("fr-fr", "nécessite un GPU NVIDIA compatible et son pilote", "ne sont pas pris en charge par cette installation", "Si cet ordinateur possède également un GPU NVIDIA")]
    [InlineData("it-it", "richiede una GPU NVIDIA e un driver compatibili", "non sono supportate da questa configurazione", "Se questo computer ha anche una GPU NVIDIA")]
    [InlineData("nl-nl", "vereist een compatibele NVIDIA-GPU en bijbehorend stuurprogramma", "worden niet ondersteund door deze installatie", "Als deze computer ook een NVIDIA-GPU heeft")]
    [InlineData("pt-br", "requer uma GPU NVIDIA compatível e seu driver", "não são compatíveis com esta instalação", "Se este computador também tiver uma GPU NVIDIA")]
    [InlineData("zh-cn", "需要兼容的 NVIDIA GPU 及其驱动程序", "不支持 Intel Arc 和其他非 NVIDIA GPU", "如果此计算机还配有 NVIDIA GPU")]
    [InlineData("zh-tw", "需要相容的 NVIDIA GPU 及其驅動程式", "不支援 Intel Arc 和其他非 NVIDIA GPU", "如果這部電腦也配備 NVIDIA GPU")]
    public void LocalAi_NoNvidiaGuidance_ExplainsManagedSupportAndConditionalDriverAdvice(
        string locale, string requirement, string unsupported, string conditionalDriverAdvice)
    {
        var resources = LoadResw(Path.Combine(GetStringsDirectory(), locale, "Resources.resw"));
        var reason = resources["LocalAi_Reason_NoNvidiaGpu"];
        Assert.Contains(requirement, reason);
        Assert.Contains("Intel Arc", reason);
        Assert.Contains(unsupported, reason);
        Assert.Contains(conditionalDriverAdvice, reason);
        Assert.False(string.IsNullOrWhiteSpace(resources["LocalAiPage_RequirementsLink.Content"]));
    }

    [Theory]
    [InlineData(12, 12, false, "The runtime volume needs 13 GiB free.")]
    [InlineData(13, 11, false, "The model cache volume needs 12 GiB free.")]
    [InlineData(12, 11, false, "The runtime volume needs 13 GiB free and the model cache volume needs 12 GiB free.")]
    [InlineData(23, 23, true, "Local AI needs 24 GiB free for the runtime and model cache together.")]
    [InlineData(100, 23, true, "Local AI needs 24 GiB free for the runtime and model cache together.")]
    public void LocalAi_DiskWarningNamesOnlyShortDestinations(int runtime, int cache, bool shared, string expected)
    {
        const long gib = 1L << 30;
        var hardware = new HostHardwareInfo(System.Runtime.InteropServices.Architecture.X64, 32 * gib, 24 * gib,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA RTX", 16 * gib, 16 * gib, CudaMajorVersion: 13, StableId: "GPU-16")],
            false, new(runtime * gib, cache * gib, shared));
        var result = LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Inkling2MiniIq3XxsModelId);
        var reason = LocalInferenceEligibilityDiagnostics.GetUnavailableReason(result);
        Assert.Equal(LocalInferenceUnavailableReasonKind.InsufficientDiskSpace, reason.Kind);
        Assert.NotNull(reason.DiskShortage);

        foreach (var directory in Directory.GetDirectories(GetStringsDirectory()))
        {
            string locale = Path.GetFileName(directory);
            var resources = LoadResw(Path.Combine(directory, "Resources.resw"));
            string text = LocalAiDiskSpaceText.Format(reason.DiskShortage,
                (key, args) => string.Format(CultureInfo.GetCultureInfo(locale), resources[key], args));
            if (locale == "en-us")
                Assert.Equal(expected, text);
            Assert.Equal(Regex.Matches(expected, @"\d+ GiB").Select(m => m.Value),
                Regex.Matches(text, @"\d+ GiB").Select(m => m.Value));
        }
    }

    [Fact]
    public void AccessibilityNames_ExistInEveryLocale()
    {
        foreach (var localeDir in Directory.GetDirectories(GetStringsDirectory()).OrderBy(p => p, StringComparer.Ordinal))
        {
            var locale = Path.GetFileName(localeDir);
            var resources = LoadResw(Path.Combine(localeDir, "Resources.resw"));
            var missing = RequiredLocalizedAccessibilityKeys
                .Where(key => !resources.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                .ToList();

            Assert.True(missing.Count == 0,
                $"Locale '{locale}' is missing localized accessibility names: {string.Join(", ", missing)}");
        }
    }

    [Fact]
    public void XamlControlsWithXUid_HaveMatchingEnUsResources()
    {
        var winUiRoot = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI");
        var resourceKeys = LoadResw(Path.Combine(GetStringsDirectory(), "en-us", "Resources.resw"))
            .Keys
            .ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();

        foreach (var xamlPath in Directory.EnumerateFiles(winUiRoot, "*.xaml", SearchOption.AllDirectories)
                     .Where(IsSourceXaml)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var relativePath = Path.GetRelativePath(TestRepositoryPaths.GetRepositoryRoot(), xamlPath);
            var doc = XDocument.Load(xamlPath, LoadOptions.SetLineInfo);

            foreach (var element in doc.Descendants())
            {
                var uid = element.Attribute(XamlNamespace + "Uid")?.Value;
                if (string.IsNullOrWhiteSpace(uid))
                    continue;

                foreach (var attribute in element.Attributes())
                {
                    var attributeName = attribute.Name.LocalName;
                    if (!LocalizableXamlAttributes.Contains(attributeName) ||
                        IsNonLocalizableXamlValue(attribute.Value))
                    {
                        continue;
                    }

                    var key = $"{uid}.{attributeName}";
                    if (!resourceKeys.Contains(key))
                    {
                        var line = element is IXmlLineInfo lineInfo && lineInfo.HasLineInfo()
                            ? lineInfo.LineNumber
                            : 0;
                        missing.Add($"{relativePath}:{line} missing {key}");
                    }
                }
            }
        }

        Assert.True(missing.Count == 0,
            "Every localizable XAML attribute on an x:Uid element must have an en-us Resources.resw key. Missing: " +
            string.Join("; ", missing.Take(50)));
    }

    private static bool IsSourceXaml(string path)
    {
        var relative = Path.GetRelativePath(TestRepositoryPaths.GetRepositoryRoot(), path);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return !segments.Contains("bin", StringComparer.OrdinalIgnoreCase) &&
               !segments.Contains("obj", StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void AllLocales_PreserveFormatPlaceholders()
    {
        var stringsDir = GetStringsDirectory();
        var referenceResw = LoadResw(Path.Combine(stringsDir, "en-us", "Resources.resw"));

        var keysWithPlaceholders = referenceResw
            .Where(kv => Regex.IsMatch(kv.Value, @"\{\d+\}"))
            .ToList();

        if (keysWithPlaceholders.Count == 0)
            return;

        var localeDirs = GetNonEnglishLocaleDirectories(stringsDir);

        foreach (var localeDir in localeDirs)
        {
            var locale = Path.GetFileName(localeDir);
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            var localeResw = LoadResw(reswPath);

            foreach (var (key, enValue) in keysWithPlaceholders)
            {
                if (!localeResw.TryGetValue(key, out var localeValue))
                    continue;

                var enPlaceholders = Regex.Matches(enValue, @"\{\d+\}")
                    .Select(m => m.Value).OrderBy(p => p).ToList();
                var localePlaceholders = Regex.Matches(localeValue, @"\{\d+\}")
                    .Select(m => m.Value).OrderBy(p => p).ToList();

                Assert.True(enPlaceholders.SequenceEqual(localePlaceholders),
                    $"Locale '{locale}', key '{key}': expected placeholders " +
                    $"[{string.Join(", ", enPlaceholders)}] but found " +
                    $"[{string.Join(", ", localePlaceholders)}]");
            }
        }
    }

    [Fact]
    public void AllSupportedLocaleDirectories_Exist()
    {
        var stringsDir = GetStringsDirectory();
        string[] expected = ["en-us", "fr-fr", "it-it", "nl-nl", "zh-cn", "zh-tw", "pt-br"];

        foreach (var locale in expected)
        {
            var dir = Path.Combine(stringsDir, locale);
            Assert.True(Directory.Exists(dir), $"Locale directory missing: {locale}");
            Assert.True(File.Exists(Path.Combine(dir, "Resources.resw")),
                $"Resources.resw missing for locale: {locale}");
        }
    }

    [Fact]
    public void LanguageOverrideWhitelist_MatchesSupportedLocaleDirectories()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var appSource = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "App.xaml.cs"));
        var whitelist = Regex.Match(
            appSource,
            @"string\[\]\s+allowedLocales\s*=\s*\[(?<locales>[^\]]+)\]",
            RegexOptions.CultureInvariant);

        Assert.True(whitelist.Success, "App language override whitelist was not found.");

        var allowedLocales = Regex.Matches(whitelist.Groups["locales"].Value, @"""(?<locale>[^""]+)""")
            .Select(match => match.Groups["locale"].Value)
            .OrderBy(locale => locale, StringComparer.OrdinalIgnoreCase);
        var resourceLocales = Directory.GetDirectories(GetStringsDirectory())
            .Select(Path.GetFileName)
            .Where(locale => locale is not null)
            .Cast<string>()
            .OrderBy(locale => locale, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(resourceLocales, allowedLocales);
    }

    [Fact]
    public void AllLocales_ContainOnboardingKeys()
    {
        var stringsDir = GetStringsDirectory();
        var localeDirs = Directory.GetDirectories(stringsDir);

        foreach (var localeDir in localeDirs)
        {
            var locale = Path.GetFileName(localeDir);
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            var keys = LoadResw(reswPath).Keys;
            var onboardingKeys = keys.Where(k => k.StartsWith("Onboarding_")).ToList();

            Assert.True(onboardingKeys.Count > 0,
                $"Locale '{locale}' has no Onboarding_* keys");
        }
    }

    /// <summary>
    /// Matches an XML entity or numeric character reference that survived XML
    /// decoding. A .resw value is stored escaped and decoded once when loaded,
    /// so a well-formed resource can never yield one of these after decoding.
    /// Seeing one means the literal text was escaped an extra time.
    /// </summary>
    private static readonly Regex SurvivingXmlEntity = new(
        @"&(?:#x?[0-9A-Fa-f]+|amp|lt|gt|quot|apos);",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [Fact]
    public void Resources_DoNotContainOverEscapedXmlEntities()
    {
        var stringsDir = GetStringsDirectory();
        var failures = new List<string>();

        foreach (var localeDir in Directory.GetDirectories(stringsDir).OrderBy(d => d, StringComparer.Ordinal))
        {
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            var locale = Path.GetFileName(localeDir);
            foreach (var (key, value) in LoadResw(reswPath))
            {
                var match = SurvivingXmlEntity.Match(value);
                if (match.Success)
                {
                    failures.Add($"{locale} :: {key} :: renders literal '{match.Value}'");
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            "Resource values must not contain XML entities that survive decoding; users see the raw " +
            "escape sequence instead of the intended character. This happens when already-escaped text " +
            "is escaped again, for example lifting a XAML attribute into .resw ('&#x2192;' becomes " +
            "'&amp;#x2192;') or re-escaping a translated value ('&amp;' becomes '&amp;amp;'). " +
            "Store the literal character instead: write an arrow as '\u2192' and an ampersand as a " +
            "single '&' in the source text, which the .resw writer escapes exactly once." +
            Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void AllLocales_ContainRuntimeOnboardingKeys()
    {
        var stringsDir = GetStringsDirectory();
        var localeDirs = Directory.GetDirectories(stringsDir);

        foreach (var localeDir in localeDirs)
        {
            var locale = Path.GetFileName(localeDir);
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            var keys = LoadResw(reswPath).Keys.ToHashSet(StringComparer.Ordinal);
            var missing = RequiredRuntimeOnboardingKeys
                .Where(key => !keys.Contains(key))
                .ToList();

            Assert.True(missing.Count == 0,
                $"Locale '{locale}' is missing runtime onboarding key(s): {string.Join(", ", missing)}");
        }
    }

    [Fact]
    public void NativeConnectionEditor_AllRuntimeReferencesResolveInEveryLocale()
    {
        var (prefix, suffixes) = ReadNativeConnectionReferences();
        var failures = new List<string>();
        foreach (var localeDir in Directory.GetDirectories(GetStringsDirectory()))
        {
            var locale = Path.GetFileName(localeDir);
            var resources = LoadResw(Path.Combine(localeDir, "Resources.resw"));
            foreach (var suffix in suffixes)
            {
                var key = prefix + suffix;
                if (!resources.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    failures.Add($"{locale}: missing {key}");
                    continue;
                }
                Assert.DoesNotContain("Onboarding_", value);
                Assert.DoesNotContain("\u2014", value);
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.Equal("Onboarding_NativeConnection_", prefix);
    }

    [Theory]
    [InlineData("en-us", "Checking the gateway connection...", "Connection attempt cancelled.")]
    [InlineData("fr-fr", "Vérification de la connexion au Gateway...", "Tentative de connexion annulée.")]
    [InlineData("it-it", "Verifica della connessione al Gateway...", "Tentativo di connessione annullato.")]
    [InlineData("nl-nl", "De verbinding met de Gateway controleren...", "Verbindingspoging geannuleerd.")]
    [InlineData("pt-br", "Verificando a conexão com o Gateway...", "Tentativa de conexão cancelada.")]
    [InlineData("zh-cn", "正在检查 Gateway 连接...", "连接尝试已取消。")]
    [InlineData("zh-tw", "正在檢查 Gateway 連線...", "連線嘗試已取消。")]
    public void NativeConnectionEditor_StatusCopyDoesNotDescribePackageInstallation(
        string locale, string checking, string cancelled)
    {
        var (prefix, suffixes) = ReadNativeConnectionReferences();
        Assert.Contains("Checking", suffixes);
        Assert.Contains("Cancelled", suffixes);
        var resources = LoadResw(Path.Combine(GetStringsDirectory(), locale, "Resources.resw"));
        Assert.Equal(checking, resources[prefix + "Checking"]);
        Assert.Equal(cancelled, resources[prefix + "Cancelled"]);
        Assert.NotEqual(checking, resources["Onboarding_Native_Checking"]);
        Assert.Contains("WinGet", resources["Onboarding_Native_Cancelled"]);
    }

    private static (string Prefix, string[] Suffixes) ReadNativeConnectionReferences()
    {
        var source = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.SetupEngine.UI", "Pages", "SetupNativeConnectionPage.xaml.cs"));
        // Follow the page's actual helper and call sites so a renamed prefix or new label
        // cannot escape validation through a separate list of expected resource keys.
        var helper = Regex.Match(source,
            """private static string S\(string key\) => SetupLocalization.GetString\("(?<prefix>[^"]+)" \+ key\);""");
        Assert.True(helper.Success, "Update this source contract if the page's localization helper changes.");
        var calls = Regex.Matches(source, """\bS\("(?<suffix>[^"]+)"\)""");
        Assert.NotEmpty(calls);
        Assert.Equal(Regex.Matches(source, @"\bS\(").Count - 1, calls.Count);
        return (helper.Groups["prefix"].Value,
            calls.Select(match => match.Groups["suffix"].Value).Distinct(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void SessionsHub_AllRuntimeReferencesResolveInEveryLocale()
    {
        var keys = ReadSessionsHubReferences();
        Assert.Contains("SessionsHub_CloudWorker", keys);
        Assert.Contains("SessionsHub_Overrides", keys);
        Assert.Contains("SessionsPage_Status_Ready", keys);
        var failures = new List<string>();
        foreach (var localeDir in Directory.GetDirectories(GetStringsDirectory()))
        {
            var locale = Path.GetFileName(localeDir);
            var resources = LoadResw(Path.Combine(localeDir, "Resources.resw"));
            failures.AddRange(keys
                .Where(key => !resources.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                .Select(key => $"{locale}: missing {key}"));
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static string[] ReadSessionsHubReferences()
    {
        const string prefix = "SessionsHub_";
        var sources = Directory.GetFiles(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Sessions"), "*.cs").Select(File.ReadAllText).ToArray();
        // A missing key renders as fallback text instead of throwing, so follow every T/F call
        // site; otherwise catalog entries lost in a merge surface only in mounted UI tests.
        Assert.Contains(sources, source => source.Contains(
            "internal static string T(string key) => LocalizationHelper.GetString(\"SessionsHub_\" + key);",
            StringComparison.Ordinal));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var unclassified = new List<string>();
        foreach (var source in sources)
        {
            foreach (Match call in Regex.Matches(source, """(?<!\w)[TF]\((?<arg>[^)]*)"""))
            {
                var arg = call.Groups["arg"].Value.Trim();
                if (Regex.IsMatch(arg, """^(string key\b|key$|key,)"""))
                    continue;
                if (Regex.Match(arg, """^"(?<key>\w+)"\s*(,|$)""") is { Success: true } literal)
                {
                    keys.Add(prefix + literal.Groups["key"].Value);
                }
                else if (Regex.Match(arg, """\?\s*"(?<a>\w+)"\s*:\s*"(?<b>\w+)"$""") is { Success: true } choice)
                {
                    keys.Add(prefix + choice.Groups["a"].Value);
                    keys.Add(prefix + choice.Groups["b"].Value);
                }
                else
                {
                    unclassified.Add(arg);
                }
            }
            foreach (Match call in Regex.Matches(source, """LocalizationHelper\.GetString\("(?<key>[^"]+)"\)"""))
                keys.Add(call.Groups["key"].Value);
        }
        Assert.True(unclassified.Count == 0,
            "Update this source contract for new Sessions localization call shapes: " + string.Join("; ", unclassified));
        return keys.ToArray();
    }

    [Fact]
    public void WorkspaceHomeTabs_AllRuntimeReferencesResolveInEveryLocale()
    {
        var source = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Windows", "WorkspaceWindow.HomeTabs.cs"));
        var cardsSource = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorAskOpenClawCards.cs"));
        // Text() prefixes WorkspaceShell_, so a key owned elsewhere renders as its raw name.
        var keys = Regex.Matches(source, """(?<![\w.])Text\("(?<key>\w+)"\)""")
            .Select(match => "WorkspaceShell_" + match.Groups["key"].Value)
            .Concat(Regex.Matches(source, """LocalizationHelper\.GetString\("(?<key>[^"]+)"\)""")
                .Select(match => match.Groups["key"].Value))
            .Concat(Regex.Matches(cardsSource, """\bL\("(?<key>[^"]+)"\s*,""")
                .Select(match => match.Groups["key"].Value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.Contains("WorkspaceShell_HomeTab_AskOpenClaw", keys);
        Assert.Contains("AskOpenClaw_ComposerPlaceholder", keys);
        Assert.Contains("AskOpenClaw_NotSentLabel", keys);
        var failures = new List<string>();
        foreach (var localeDir in Directory.GetDirectories(GetStringsDirectory()))
        {
            var locale = Path.GetFileName(localeDir);
            var resources = LoadResw(Path.Combine(localeDir, "Resources.resw"));
            failures.AddRange(keys
                .Where(key => !resources.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                .Select(key => $"{locale}: missing {key}"));
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void NoLocale_HasDuplicateKeys()
    {
        var stringsDir = GetStringsDirectory();
        var localeDirs = Directory.GetDirectories(stringsDir);

        foreach (var localeDir in localeDirs)
        {
            var locale = Path.GetFileName(localeDir);
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            var doc = System.Xml.Linq.XDocument.Load(reswPath);
            var names = doc.Descendants("data")
                .Select(e => e.Attribute("name")!.Value)
                .ToList();

            var duplicates = names.GroupBy(n => n)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            Assert.True(duplicates.Count == 0,
                $"Locale '{locale}' has duplicate keys: {string.Join(", ", duplicates)}");
        }
    }

    [Fact]
    public void NoLocale_HasStrayTextOutsideResourceElements()
    {
        var offenders = new List<string>();
        foreach (var localeDir in Directory.GetDirectories(GetStringsDirectory()).OrderBy(d => d, StringComparer.Ordinal))
        {
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            var locale = Path.GetFileName(localeDir);
            foreach (var text in XDocument.Load(reswPath).Root!.Nodes().OfType<XText>())
            {
                if (!string.IsNullOrWhiteSpace(text.Value))
                    offenders.Add($"{locale}: '{text.Value.Trim()}'");
            }
        }

        Assert.True(offenders.Count == 0,
            "Resources.resw files contain text outside <data>/<resheader> elements (merge residue?): " +
            string.Join("; ", offenders));
    }

    [Fact]
    public void NoLocale_HasWindows1252MojibakeValues()
    {
        var stringsDir = GetStringsDirectory();
        var localeDirs = Directory.GetDirectories(stringsDir);
        var offenders = new List<string>();

        foreach (var localeDir in localeDirs)
        {
            var locale = Path.GetFileName(localeDir);
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            foreach (var (key, value) in LoadResw(reswPath))
            {
                if (TryDecodeKnownMojibake(value, out var decoded))
                    offenders.Add($"{locale}::{key} decodes to '{decoded}'");
            }
        }

        Assert.True(offenders.Count == 0,
            $"Found {offenders.Count} Windows-1252 mojibake resource value(s): " +
            string.Join("; ", offenders.Take(20)));
    }

    [Fact]
    public void AllLocales_HaveSameKeyCount()
    {
        var stringsDir = GetStringsDirectory();
        var referencePath = Path.Combine(stringsDir, "en-us", "Resources.resw");
        var referenceResw = LoadResw(referencePath);
        var referenceCount = referenceResw.Count - EnUsOnlyFallbackResourceKeys.Count(referenceResw.ContainsKey);

        var localeDirs = Directory.GetDirectories(stringsDir);
        foreach (var localeDir in localeDirs)
        {
            var locale = Path.GetFileName(localeDir);
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;

            var localeResw = LoadResw(reswPath);
            var count = localeResw.Count - EnUsOnlyFallbackResourceKeys.Count(localeResw.ContainsKey);
            Assert.Equal(referenceCount, count);
        }
    }

    /// <summary>
    /// Catches empty-value drift: an intentionally-cleared translation would surface in
    /// the UI either as a blank string OR (with LocalizationHelper.GetString's fallback)
    /// as the raw resource key. Either is a shipping bug; this test makes it a build
    /// failure instead.
    /// </summary>
    [Fact]
    public void NoLocale_HasEmptyOrWhitespaceValues()
    {
        var stringsDir = GetStringsDirectory();
        var localeDirs = Directory.GetDirectories(stringsDir);
        var empties = new List<string>();
        foreach (var localeDir in localeDirs)
        {
            var reswPath = Path.Combine(localeDir, "Resources.resw");
            if (!File.Exists(reswPath)) continue;
            var locale = Path.GetFileName(localeDir);
            foreach (var (key, value) in LoadResw(reswPath))
            {
                if (string.IsNullOrWhiteSpace(value))
                    empties.Add($"{locale}::{key}");
            }
        }
        Assert.True(empties.Count == 0,
            $"Found {empties.Count} resw entries with empty/whitespace values: {string.Join(", ", empties)}");
    }

    // Issue #2186: workspace navigation, account menu and application settings copy
    // reported in English on zh-CN Windows.
    [Theory]
    [InlineData("zh-cn")]
    [InlineData("zh-tw")]
    public void WorkspaceNavigationAndSettingsCopy_IsTranslatedForChinese(string locale)
    {
        string[] keys =
        [
            "WorkspaceShell_Home",
            "WorkspaceShell_Sessions",
            "WorkspaceShell_SessionsLabel.Text",
            "WorkspaceShell_NoSessions",
            "WorkspaceShell_Settings",
            "WorkspaceShell_PairDevice",
            "WorkspaceShell_Help",
            "WorkspaceShell_GetApps",
            "WorkspaceShell_ConnectionTimeline",
            "WorkspaceShell_About",
            "DiagnosticsPage_Card_EventTimeline.Header",
            "SettingsPage_GatewayInfoExpander.Header",
            "SettingsRow_AutoStart_Description.Text",
            "SettingsRow_GlobalHotkey_Description.Text",
            "SettingsRow_LegacyChat_Description.Text",
            "SettingsRow_Notifications_Description.Text",
            "SettingsRow_NotifSound_Description.Text",
            "SettingsRow_ScreenRec_Description.Text",
            "SettingsRow_CamRec_Description.Text",
        ];
        var stringsDir = GetStringsDirectory();
        var english = LoadResw(Path.Combine(stringsDir, "en-us", "Resources.resw"));
        var localized = LoadResw(Path.Combine(stringsDir, locale, "Resources.resw"));

        var untranslated = keys.Where(k => localized[k] == english[k]).ToList();

        Assert.True(untranslated.Count == 0, $"{locale} still uses English for: {string.Join(", ", untranslated)}");
    }

    [Fact]
    public void Resources_AreTranslatedAllOrNoneAcrossNonEnglishLocales()
    {
        var stringsDir = GetStringsDirectory();
        var referenceResw = LoadResw(Path.Combine(stringsDir, "en-us", "Resources.resw"));
        var localeResw = GetNonEnglishLocaleDirectories(stringsDir)
            .Select(d => (Locale: Path.GetFileName(d), Resources: LoadResw(Path.Combine(d, "Resources.resw"))))
            .ToList();

        Assert.NotEmpty(localeResw);

        var partial = new List<string>();
        var identicalWithoutRationale = new List<string>();

        foreach (var (key, enValue) in referenceResw.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var identicalLocales = localeResw
                .Where(l => l.Resources.TryGetValue(key, out var value) && value == enValue)
                .Select(l => l.Locale)
                .ToList();

            if (identicalLocales.Count == 0)
                continue;

            if (identicalLocales.Count != localeResw.Count)
            {
                // These ordinary words and compact duration units are identical in these languages.
                string[] naturalLoanwordLocales = key switch
                {
                    "Onboarding_V2_LocalAiModel.Header" or "HubWindow_NavigationViewItemHeader_Model.Content" or
                        "LocalAiPage_ModelSelector.Header" => ["nl-nl"],
                    "Onboarding_V2_ProfileReadOnlyTitle.Text" or "SandboxPage_PresetStrict.Text" => ["fr-fr"],
                    "Onboarding_V2_ProfileFullTitle.Text" or "SandboxPage_PresetOpen.Text" => ["nl-nl"],
                    "Onboarding_V2_Microphone" or "Onboarding_V2_Notifications"
                        or "HubWindow_NavigationViewItem_145.Content"
                        or "Inbox_TabMentions" => ["fr-fr"],
                    "Onboarding_V2_Tokens" => ["nl-nl", "pt-br"],
                    "Dashboards_Title" or "HubWindow_NavDashboards.Content" or "Dashboards_Live" => ["nl-nl"],
                    // Usage page cognates: the natural term in these languages.
                    "Usage_Metric_Tokens" => ["nl-nl", "pt-br"],
                    "Usage_Overview_Messages" or "Usage_Overview_Sessions" or "Usage_Sessions_Title" or "Usage_Options"
                        or "WorkspaceShell_Sessions" or "WorkspaceShell_SessionsLabel.Text" => ["fr-fr"],
                    "Usage_Facet_agent" or "Usage_Contributors_Agent" => ["fr-fr", "nl-nl"],
                    "Usage_Facet_model" => ["nl-nl"],
                    "Systems_Capability_Browser" or "Systems_Capability_Camera" => ["nl-nl"],
                    "Systems_Capability_Canvas" => ["nl-nl", "pt-br"],
                    "Systems_Capability_Notifications" or "Systems_Diagnostics" => ["fr-fr"],
                    "Systems_Age_Days" => ["nl-nl", "pt-br"],
                    "Systems_Age_Hours" => ["fr-fr", "pt-br"],
                    "Systems_Age_Minutes" or "Systems_Age_Seconds" => ["fr-fr", "nl-nl", "pt-br"],
                    "Systems_Stats_Title" => ["nl-nl"],
                    "Systems_Number_0" => ["pt-br"],
                    "Systems_Number_6" => ["fr-fr"],
                    "Search_Dashboard" or "Search_Group_Dashboard" or "Search_Dashboard_Apps" or
                        "Search_Dashboard_Dashboards" or "Search_Group_Chats" or "Chat_Panel_Dashboard" => ["nl-nl"],
                    "Search_Dashboard_Plugins" => ["pt-br"],
                    "Search_Dashboard_Secrets" => ["fr-fr"],
                    "Search_Group_Agents" => ["fr-fr", "nl-nl"],
                    // The web's lowercase code-block label is the same word in French and Dutch.
                    "Chat_Code_LanguageFallback" => ["fr-fr", "nl-nl"],
                    // Dutch uses the English loanword for the web's subagent count.
                    "Chat_Activity_SubagentOne" or "Chat_Activity_SubagentMany" => ["nl-nl"],
                    // Key-cap label printed on those locales' keyboards; French keyboards print "Échap".
                    "SettingsShell_BackToAppKeyHint" => ["nl-nl", "pt-br", "zh-cn", "zh-tw"],
                    _ => [],
                };
                if (AutomationsIdenticalLocales.TryGetValue(key, out var automationsLocales))
                    naturalLoanwordLocales = automationsLocales;
                if (ItalianIdenticalResourceKeys.Contains(key))
                    naturalLoanwordLocales = [.. naturalLoanwordLocales, "it-it"];
                if (naturalLoanwordLocales.Length > 0 &&
                    identicalLocales.Order().SequenceEqual(naturalLoanwordLocales.Order()))
                    continue;

                // Allow Latin-script loanwords (e.g. "OK") to be identical
                // across en-us/fr-fr/nl-nl while still being translated for
                // non-Latin-script locales (zh-CN, zh-TW).
                if (LatinScriptInvariantResourceKeys.Contains(key)
                    && identicalLocales.All(l => LatinScriptLocales.Contains(l))
                    && LatinScriptLocales.All(l => identicalLocales.Contains(l, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }
                partial.Add($"{key} ({enValue}) identical in [{string.Join(", ", identicalLocales)}]");
                continue;
            }

            if (!IsInvariantOrDeferred(key, enValue))
                identicalWithoutRationale.Add($"{key} ({enValue})");
        }

        Assert.True(partial.Count == 0,
            "Resources must be translated in all non-English locales or invariant in all. Partial entries: " +
            string.Join("; ", partial.Take(20)));
        Assert.True(identicalWithoutRationale.Count == 0,
            "Resources identical to en-us in every non-English locale need an invariant/deferred rationale. Entries: " +
            string.Join("; ", identicalWithoutRationale.Take(20)));
    }

    [Fact]
    public void SandboxComposer_UsesExistingLocalizedSurfaceNames()
    {
        foreach (var localeDirectory in Directory.EnumerateDirectories(GetStringsDirectory()))
        {
            var resources = LoadResw(Path.Combine(localeDirectory, "Resources.resw"));
            var title = resources["Chat_Composer_Sandbox_Title"];
            Assert.Contains(title, resources["SandboxPage_StatusOnTitle"], StringComparison.OrdinalIgnoreCase);
            Assert.Contains(resources["HubWindow_NavigationViewItem_Sandbox.Content"],
                resources["Chat_Composer_Sandbox_OpenSettings"], StringComparison.OrdinalIgnoreCase);
        }
    }
}
