// <summary>
// Defines setup input, mutable pipeline context, and result contracts shared by CLI and UI setup hosts.
// Setup steps exchange only transaction-scoped state through SetupContext; configuration is loaded before
// execution and result helpers classify success, retryable failure, terminal failure, and restart needs.
// Usage:
//   var context = new SetupContext(config, logger, journal, commands, cancellationToken);
//   StepResult result = await step.ExecuteAsync(context, cancellationToken);
//   // The runner uses result.Outcome and context state to continue or roll back the transaction.
// </summary>

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared;
using OpenClaw.Shared.FileTransfer;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;

namespace OpenClaw.SetupEngine;

// ─── Configuration ───

/// <summary>Contains the persisted and runtime-only inputs that configure one setup transaction.</summary>
public sealed class SetupConfig
{
    public string DistroName { get; set; } = "OpenClawGateway";
    public int GatewayPort { get; set; } = 18789;
    public string BaseDistro { get; set; } = "Ubuntu-24.04";
    public bool SkipPermissions { get; set; }
    public bool SkipWizard { get; set; }
    public bool Headless { get; set; }
    public bool AutoApprovePairing { get; set; }
    public bool RollbackOnFailure { get; set; }
    public int RollbackTimeoutSeconds { get; set; } = 60;
    public bool CleanBeforeRun { get; set; }
    public bool DryRun { get; set; }
    /// <summary>
    /// Set only by --confirm-destructive. Grants consent to remove WSL state that is not proven
    /// app-owned and to run a live uninstall. Runtime-only, so a config file cannot grant it.
    /// </summary>
    [JsonIgnore]
    public bool ConfirmDestructive { get; set; }
    [JsonIgnore]
    public string? ConfirmedDestructiveDistroName { get; set; }
    /// <summary>
    /// Set by --preserve-existing when the caller has not authorized replacement. Setup refuses
    /// to start, or to remove a WSL distro or its data, if existing state is present, even when
    /// that state is app-owned. Wins over ConfirmDestructive and ConfirmedDestructiveDistroName.
    /// </summary>
    [JsonIgnore]
    public bool PreserveExisting { get; set; }
    public string LogLevel { get; set; } = "trace";
    public string? LogPath { get; set; }
    public string? GatewayUrl { get; set; }
    public string? BootstrapToken { get; set; }
    public Dictionary<string, string>? WizardAnswers { get; set; }
    [JsonIgnore]
    public bool UsesBundledDefaultConfig { get; set; }
    [JsonIgnore]
    public string? LocalAiRecoveryGatewayId { get; set; }
    [JsonIgnore]
    public bool NativeLocalAiAcquisition { get; set; }

    // Nested config sections — everything is configurable
    public WslConfig Wsl { get; set; } = new();
    public GatewayConfig Gateway { get; set; } = new();
    public CapabilitiesConfig Capabilities { get; set; } = new();
    public TraySettingsConfig Settings { get; set; } = new();
    public PairingConfig Pairing { get; set; } = new();
    public WindowsNodeContextConfig WindowsNodeContext { get; set; } = new();
    public TailscaleConfig Tailscale { get; set; } = new();
    public LocalAiConfig LocalAi { get; set; } = new();

    public string EffectiveGatewayUrl => GatewayUrl ?? $"ws://127.0.0.1:{GatewayPort}";

    /// <summary>Loads a setup configuration from JSON using the setup serialization contract.</summary>
    public static SetupConfig LoadFromFile(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<SetupConfig>(json, JsonOptions)
            ?? throw new JsonException("Config file must contain a JSON object.");
    }

    /// <summary>Attempts to load a setup configuration and returns a user-facing parse error on failure.</summary>
    public static bool TryLoadFromFile(
        string path,
        [NotNullWhen(true)] out SetupConfig? config,
        out string? error)
    {
        try
        {
            config = LoadFromFile(path);
            error = null;
            return true;
        }
        catch (Exception ex) when (
            ex is IOException
            or UnauthorizedAccessException
            or JsonException
            or ArgumentException
            or NotSupportedException)
        {
            config = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Overlays supported setup environment variables onto a configuration.</summary>
    public static SetupConfig FromEnvironment(SetupConfig? baseConfig = null)
    {
        var config = baseConfig ?? new SetupConfig();

        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_DISTRO") is { Length: > 0 } distro)
            config.DistroName = distro;
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_PORT") is { Length: > 0 } port && int.TryParse(port, out var p))
            config.GatewayPort = p;
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_HEADLESS") is "1" or "true")
            config.Headless = true;
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_LOG_PATH") is { Length: > 0 } logPath)
            config.LogPath = logPath;
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_TAILSCALE") is "1" or "true")
            config.Tailscale.Enabled = true;
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_TAILSCALE_TRUST_AUTH") is "1" or "true")
        {
            config.Tailscale.Enabled = true;
            config.Tailscale.TrustTailscaleAuth = true;
        }
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_TAILSCALE_AUTH") is { Length: > 0 } authMode &&
            TailscaleConfig.TryParseAuthMode(authMode, out var parsedAuthMode))
            config.Tailscale.AuthMode = parsedAuthMode;
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_TAILSCALE_HOSTNAME") is { Length: > 0 } hostname)
            config.Tailscale.Hostname = hostname;
        if (Environment.GetEnvironmentVariable("OPENCLAW_SETUP_TAILSCALE_AUTH_KEY") is { Length: > 0 } authKey)
            config.Tailscale.AuthKey = authKey;

        return config;
    }

    /// <summary>Applies interactive UI defaults to this configuration and returns it for chaining.</summary>
    public SetupConfig ApplyUiDefaults(bool rollbackOnFailure = true)
    {
        Headless = false;
        RollbackOnFailure = rollbackOnFailure;
        return this;
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    /// <summary>
    /// Minimal write-only options for producing human-readable JSON files.
    /// Shared to avoid repeated heap allocation at call sites.
    /// </summary>
    internal static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true
    };
}

// ─── WSL Configuration ───

// Native local inference is disabled for programmatic and backward-compatible
// configs. The bundled product config explicitly enables it for onboarding.
/// <summary>Contains Local AI selection, timeout, and user-consent settings for setup.</summary>
public sealed class LocalAiConfig
{
    public bool Enabled { get; set; }
    public string? SelectedModelId { get; set; }
    /// <summary>Runtime-only effective profile selected from detected GPU capacity.</summary>
    [JsonIgnore]
    public string? SelectedProfileId { get; set; }
    /// <summary>
    /// Runtime-only model ID proven by the existing installation receipt for a pinned
    /// recovery. It authorizes retired-catalog lookup only for that exact selection.
    /// </summary>
    [JsonIgnore]
    internal string? InstalledReceiptModelId { get; set; }
    /// <summary>
    /// Runtime-only recorded plan for a pinned recovery whose model the catalog cannot
    /// re-derive (Bolt's fixed tiers, custom Hugging Face models).
    /// </summary>
    [JsonIgnore]
    internal OpenClaw.Shared.Inference.Catalog.LocalInferencePlan? PinnedPlan { get; set; }
    /// <summary>Managed llama-server port. Zero selects a free loopback port during setup.</summary>
    public int Port { get; set; }
    public bool WslMirroredNetworkingConsent { get; set; }
    /// <summary>
    /// How long the managed llama-server router may take to report healthy. The first
    /// start after an install pays a Windows Defender scan of the freshly extracted
    /// ~700 MB CUDA runtime (measured 26.0 s cold, 0.17 s once cached), so this has to
    /// clear that comfortably or a clean install fails the race non-deterministically.
    /// </summary>
    public int HealthTimeoutSeconds { get; set; } = 90;
    public int AcquisitionTimeoutSeconds { get; set; } = 7_200;
    public int InferenceTimeoutSeconds { get; set; } = 600;
}

/// <summary>Contains WSL distribution settings used while provisioning the managed Gateway.</summary>
public sealed class WslConfig
{
    private static readonly System.Text.RegularExpressions.Regex s_linuxUserNamePattern =
        new(@"\A[a-z_][a-z0-9_-]{0,31}\z", System.Text.RegularExpressions.RegexOptions.Compiled);

    public string User { get; set; } = "openclaw";
    public bool Systemd { get; set; } = true;
    public bool Interop { get; set; } = false;
    public bool AppendWindowsPath { get; set; } = false;
    public bool Automount { get; set; } = false;
    public bool MountFsTab { get; set; } = false;
    public bool UseWindowsTimezone { get; set; } = true;
    public string? Memory { get; set; }
    public string? Swap { get; set; }

    public static bool IsValidLinuxUserName(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && s_linuxUserNamePattern.IsMatch(value);

    /// <summary>Resolves the managed account before Settings opens the setup window.</summary>
    public static string? ResolveSetupUser(string[] setupArguments)
    {
        if (!SetupWindowCommandLine.TryParse(setupArguments, out var parsed, out _))
            return null;
        var path = parsed.ConfigPath ?? SetupWindowCommandLine.FindBundledConfig();
        return path is not null && SetupConfig.TryLoadFromFile(path, out var config, out _)
            ? config.Wsl?.User : null;
    }
}

// ─── Gateway Configuration ───

/// <summary>Contains Gateway installation and runtime settings for setup.</summary>
public sealed class GatewayConfig
{
    public string Bind { get; set; } = "loopback";
    public string? InstallUrl { get; set; }
    // Compatibility input from the former recommended/fallback/exact policy.
    // ValidateAndApply translates it into Version and then clears it.
    public string? Selection { get; set; }
    // Upstream installer selector: null defaults to latest; tags and exact package versions are supported.
    public string? Version { get; set; }
    // Optional exact stable version offered after a typed compatibility failure.
    public string? FallbackVersion { get; set; }
    [JsonIgnore]
    public string? InstalledVersion { get; set; }
    // Runtime-only input for the explicit headless release-candidate validation lane.
    [JsonIgnore]
    public string? ValidationPackagePath { get; set; }
    public int HealthTimeoutSeconds { get; set; } = 90;
    public string ReloadMode { get; set; } = "hybrid";
    public string AuthMode { get; set; } = "token";
    public Dictionary<string, string>? ExtraConfig { get; set; }
}

// ─── Capabilities Configuration ───

/// <summary>Contains capability selections used to configure the Windows node.</summary>
public sealed class CapabilitiesConfig
{
    public bool System { get; set; } = true;
    public bool Canvas { get; set; } = true;
    public bool Screen { get; set; } = true;
    public bool Camera { get; set; } = true;
    public bool Location { get; set; } = true;
    public bool Browser { get; set; } = true;
    public bool Device { get; set; } = true;
    public bool Tts { get; set; } = true;
    public bool Stt { get; set; } = true;

    /// <summary>
    /// Returns the list of enabled capability categories and their commands
    /// for registration on the WindowsNodeClient.
    /// </summary>
    public IReadOnlyList<(string Category, string[] Commands)> GetEnabledCapabilities()
    {
        var result = new List<(string, string[])>
        {
            ("file", FileCommandParser.Commands.ToArray())
        };

        if (System) result.Add(("system", ["system.notify", "system.run", "system.run.prepare", "system.which", "system.execApprovals.get", "system.execApprovals.set"]));
        if (Canvas) result.Add(("canvas", ["canvas.present", "canvas.hide", "canvas.navigate", "canvas.eval", "canvas.snapshot", "canvas.a2ui.push", "canvas.a2ui.pushJSONL", "canvas.a2ui.reset", "canvas.a2ui.dump", "canvas.caps"]));
        if (Screen) result.Add(("screen", ["screen.snapshot", "screen.record"]));
        if (Camera) result.Add(("camera", ["camera.list", "camera.snap", "camera.clip"]));
        if (Location) result.Add(("location", ["location.get"]));
        if (Tts) result.Add(("tts", ["tts.speak", "tts.status"]));
        if (Stt) result.Add(("stt", ["stt.transcribe", "stt.listen", "stt.status"]));
        if (Device) result.Add(("device", ["device.info", "device.status"]));
        if (Browser) result.Add(("browser", ["browser.proxy"]));

        return result;
    }

    public IReadOnlyList<string> GetEnabledCommandIds()
        => GetEnabledCapabilities()
            .SelectMany(capability => capability.Commands)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

// ─── Tray Settings (written to settings.json) ───

/// <summary>Contains tray settings patches written by setup after provisioning succeeds.</summary>
public sealed class TraySettingsConfig
{
    public OpenClaw.Shared.SystemRunAccessPreset? SystemRunPreset { get; set; }
    public bool SystemRunPresetIsExplicit { get; set; }
    public bool EnableNodeMode { get; set; } = true;
    public bool? EnableMcpServer { get; set; }
    public bool? NodeOllamaInferenceEnabled { get; set; }
    public bool? EnableManagedLocalGatewayAutoRepair { get; set; }
    public bool AutoStart { get; set; } = false;
    public bool NodeSystemRunEnabled { get; set; } = true;
    public bool NodeCanvasEnabled { get; set; } = true;
    public bool NodeScreenEnabled { get; set; } = true;
    public bool NodeCameraEnabled { get; set; } = true;
    public bool NodeLocationEnabled { get; set; } = true;
    public bool NodeBrowserProxyEnabled { get; set; } = true;
    public bool NodeTtsEnabled { get; set; } = true;
    public bool NodeSttEnabled { get; set; } = true;

    public IReadOnlyDictionary<string, bool> CreatePatch(bool? startup, bool startupOnly = false)
    {
        var patch = new Dictionary<string, bool>();
        if (startup is { } selected) patch["AutoStart"] = selected;
        if (startupOnly) return patch;
        patch["EnableNodeMode"] = EnableNodeMode;
        patch["NodeSystemRunEnabled"] = NodeSystemRunEnabled;
        patch["NodeCanvasEnabled"] = NodeCanvasEnabled;
        patch["NodeScreenEnabled"] = NodeScreenEnabled;
        patch["NodeCameraEnabled"] = NodeCameraEnabled;
        patch["NodeLocationEnabled"] = NodeLocationEnabled;
        patch["NodeBrowserProxyEnabled"] = NodeBrowserProxyEnabled;
        patch["NodeTtsEnabled"] = NodeTtsEnabled;
        patch["NodeSttEnabled"] = NodeSttEnabled;
        if (EnableMcpServer is { } mcp) patch["EnableMcpServer"] = mcp;
        if (NodeOllamaInferenceEnabled is { } ollama) patch["NodeOllamaInferenceEnabled"] = ollama;
        if (EnableManagedLocalGatewayAutoRepair is { } repair) patch["EnableManagedLocalGatewayAutoRepair"] = repair;
        return patch;
    }

    /// <summary>
    /// Merges these settings into an existing settings.json (or creates a new one).
    /// Only overwrites the fields we control — preserves all other user settings.
    /// </summary>
    public void MergeIntoSettingsFile(
        string settingsPath, bool includeAutoStart = true, bool defaultManagedAutoRepair = true)
        => MergeSettingsFile(settingsPath, CreatePatch(includeAutoStart ? AutoStart : null),
            defaultManagedAutoRepair);

    public void MergeCapabilitiesIntoSettingsFile(string settingsPath)
    {
        var patch = CreatePatch(null)
            .Where(setting => setting.Key is not (
                "EnableMcpServer" or "NodeOllamaInferenceEnabled" or "EnableManagedLocalGatewayAutoRepair"))
            .ToDictionary(setting => setting.Key, setting => setting.Value);
        MergeSettingsFile(settingsPath, patch, defaultManagedAutoRepair: false);
    }

    private void MergeSettingsFile(
        string settingsPath, IReadOnlyDictionary<string, bool> setupOwnedSettings, bool defaultManagedAutoRepair)
    {
        using var lease = PersistenceFileLease.Acquire(settingsPath);
        Dictionary<string, JsonElement>? existing = null;

        if (File.Exists(settingsPath))
        {
            try
            {
                var content = File.ReadAllText(settingsPath);
                existing = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(content, SetupConfig.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw BackupCorruptSettingsFile(settingsPath, ex);
            }
        }

        var settings = new Dictionary<string, object>();
        if (existing != null)
        {
            foreach (var kvp in existing)
                settings[kvp.Key] = kvp.Value;
        }
        foreach (var key in settings.Keys.Where(key =>
            key.Equals("SystemRunSandboxEnabled", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("SystemRunBlockHostFallbackWhenMxcUnavailable", StringComparison.OrdinalIgnoreCase)).ToArray())
            settings.Remove(key);

        foreach (var kvp in setupOwnedSettings)
            settings[kvp.Key] = kvp.Value;

        if (SystemRunPreset is { } preset && (SystemRunPresetIsExplicit || existing is null || existing.Count == 0 ||
            existing.TryGetValue("SystemRunFilesystemScope", out var scope) && scope.ValueKind == JsonValueKind.Null))
        {
            var permissions = OpenClaw.Shared.SystemRunPermissionPresets.Apply(new OpenClaw.Shared.SettingsData(), preset);
            settings["SystemRunFilesystemScope"] = permissions.SystemRunFilesystemScope!;
            settings["SystemRunAllowOutbound"] = permissions.SystemRunAllowOutbound;
            settings["SandboxDocumentsAccess"] = null!;
            settings["SandboxDownloadsAccess"] = null!;
            settings["SandboxDesktopAccess"] = null!;
            settings["SandboxCustomFolders"] = Array.Empty<OpenClaw.Shared.SandboxCustomFolder>();
        }

        const string autoRepairKey = "EnableManagedLocalGatewayAutoRepair";
        if (defaultManagedAutoRepair && !settings.ContainsKey(autoRepairKey))
            settings[autoRepairKey] = true;

        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        var json = JsonSerializer.Serialize(settings, SetupConfig.JsonWriteOptions);
        AtomicFile.WriteAllText(settingsPath, json);
        SystemRunPresetIsExplicit = false;
    }

    public static void UpdateAutoStartInSettingsFile(string settingsPath, bool autoStart)
    {
        using var lease = PersistenceFileLease.Acquire(settingsPath);
        Dictionary<string, JsonElement>? existing = null;

        if (File.Exists(settingsPath))
        {
            try
            {
                var content = File.ReadAllText(settingsPath);
                existing = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(content, SetupConfig.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw BackupCorruptSettingsFile(settingsPath, ex);
            }
        }

        var settings = new Dictionary<string, object>();
        if (existing != null)
        {
            foreach (var kvp in existing)
                settings[kvp.Key] = kvp.Value;
        }

        settings["AutoStart"] = autoStart;

        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        var json = JsonSerializer.Serialize(settings, SetupConfig.JsonWriteOptions);
        AtomicFile.WriteAllText(settingsPath, json);
    }

    public void ApplyCapabilities(CapabilitiesConfig capabilities)
    {
        // Device info has no independent runtime setting; it is always registered
        // when node mode is enabled.
        NodeSystemRunEnabled = capabilities.System;
        NodeCanvasEnabled = capabilities.Canvas;
        NodeScreenEnabled = capabilities.Screen;
        NodeCameraEnabled = capabilities.Camera;
        NodeLocationEnabled = capabilities.Location;
        NodeBrowserProxyEnabled = capabilities.Browser;
        NodeTtsEnabled = capabilities.Tts;
        NodeSttEnabled = capabilities.Stt;
    }

    private static InvalidDataException BackupCorruptSettingsFile(string settingsPath, JsonException ex)
    {
        var backupPath = settingsPath + $".corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.bak";
        File.Copy(settingsPath, backupPath, overwrite: false);
        return new InvalidDataException($"settings.json is corrupt; backed up to {backupPath}", ex);
    }
}

// ─── Pairing Configuration ───

/// <summary>Contains the timeout used while setup waits for pairing approval.</summary>
public sealed class PairingConfig
{
    public int TimeoutSeconds { get; set; } = 60;
}

// ─── Windows Node Context Injection ───

/// <summary>Contains settings for injecting managed Windows node context into the Gateway workspace.</summary>
public sealed class WindowsNodeContextConfig
{
    public bool Enabled { get; set; } = true;
    public string? WorkspacePath { get; set; }
    public int TimeoutSeconds { get; set; } = 180;
}

// ─── Tailscale Serve Configuration ───

/// <summary>Chooses whether optional Tailscale setup uses interactive browser approval or an auth key.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TailscaleAuthMode>))]
public enum TailscaleAuthMode
{
    Browser,
    AuthKey
}

/// <summary>Contains optional Tailscale authentication and Serve configuration for setup.</summary>
public sealed class TailscaleConfig
{
    public bool Enabled { get; set; }
    /// <summary>
    /// Allows verified Tailscale identity headers to participate in gateway
    /// authentication. Disabled by default so Serve does not expand the
    /// gateway's authorization boundary without an explicit choice.
    /// </summary>
    public bool TrustTailscaleAuth { get; set; }
    public TailscaleAuthMode AuthMode { get; set; } = TailscaleAuthMode.Browser;
    public string? Hostname { get; set; }
    public int AuthTimeoutSeconds { get; set; } = 300;
    /// <summary>
    /// Maximum time to wait for a tailnet HTTPS approval and its Serve route.
    /// This is separate from node authorization because an administrator may
    /// approve tailnet HTTPS after the device has already joined.
    /// </summary>
    public int ServeApprovalTimeoutSeconds { get; set; } = 300;

    [JsonIgnore]
    public string? AuthKey { get; set; }

    // Discovered from Windows Tailscale status. Keep this runtime-only so a
    // previously observed tailnet is never persisted as setup input.
    [JsonIgnore]
    public string? TailnetDnsSuffix { get; set; }

    public string EffectiveHostname => TailscaleSetupPolicy.NormalizeHostname(
        Hostname,
        Environment.MachineName);

    internal static bool TryParseAuthMode(string value, out TailscaleAuthMode mode)
    {
        var normalized = value.Trim().Replace("-", string.Empty, StringComparison.Ordinal);
        return Enum.TryParse(normalized, ignoreCase: true, out mode);
    }
}

/// <summary>Describes an external authorization interaction requested by a setup step.</summary>
public sealed record ExternalAuthorizationRequest(
    string Provider,
    Uri AuthorizationUri,
    string Message);

/// <summary>Presents an external authorization request for an interactive setup host.</summary>
public interface IExternalAuthorizationPresenter
{
    /// <summary>Presents the request and returns when the host has handed it to the user.</summary>
    Task PresentAsync(ExternalAuthorizationRequest request, CancellationToken cancellationToken);
}

/// <summary>Writes authorization instructions to the console for headless setup.</summary>
public sealed class ConsoleExternalAuthorizationPresenter : IExternalAuthorizationPresenter
{
    /// <summary>Writes the authorization URL and message without performing browser automation.</summary>
    public Task PresentAsync(ExternalAuthorizationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Console.WriteLine();
        Console.WriteLine(request.Message);
        Console.WriteLine(request.AuthorizationUri.AbsoluteUri);
        Console.WriteLine();
        return Task.CompletedTask;
    }
}

// ─── Step Result ───

/// <summary>Classifies whether a setup step succeeded, skipped, failed, or needs restart before retrying.</summary>
public enum StepOutcome { Success, Skipped, Failed, FailedTerminal }

/// <summary>
/// Root-cause evidence for a Local AI failure. The step message reports what OpenClaw observed
/// (an HTTP status, a timeout); these are llama-server's own words about why, plus the directory
/// holding its logs — which is not the setup log directory the UI otherwise links to.
/// </summary>
public sealed record LocalAiFailureDetail(IReadOnlyList<string> Diagnostics, string LogDirectory);

/// <summary>Represents the outcome, diagnostic, and restart requirement of one setup step.</summary>
public sealed record StepResult(
    StepOutcome Outcome,
    string? Message = null,
    Exception? Error = null,
    LocalAiFailureDetail? Detail = null)
{
    public bool RequiresRestart { get; init; }
    internal bool GatewayRestartServingOwnerUnavailable { get; init; }
    internal bool GatewayRestartIntentContention { get; init; }

    public static StepResult Ok(string? message = null) => new(StepOutcome.Success, message);
    public static StepResult Skip(string reason) => new(StepOutcome.Skipped, reason);
    public static StepResult Fail(string message, Exception? ex = null, LocalAiFailureDetail? detail = null) =>
        new(StepOutcome.Failed, message, ex, detail);
    public static StepResult Terminal(string message, Exception? ex = null, LocalAiFailureDetail? detail = null) =>
        new(StepOutcome.FailedTerminal, message, ex, detail);
    public static StepResult RestartRequired(string message) =>
        new(StepOutcome.FailedTerminal, message) { RequiresRestart = true };

    public bool IsSuccess => Outcome is StepOutcome.Success or StepOutcome.Skipped;
}

// ─── Setup Context ───

/// <summary>Holds transaction-scoped state shared by ordered setup steps and their rollback paths.</summary>
public sealed class SetupContext
{
    public SetupConfig Config { get; }
    public SetupLogger Logger { get; }
    public TransactionJournal Journal { get; }
    public ICommandRunner Commands { get; }
    public CancellationToken CancellationToken { get; }

    // Accumulated state from steps
    public string? DistroName { get; set; }
    public string? GatewayUrl { get; set; }
    public string? SharedGatewayToken { get; set; }
    public string? BootstrapToken { get; set; }
    public string? GatewayRecordId { get; set; }
    [JsonIgnore]
    public GatewayRegistrySnapshot? ExpectedGatewayRegistry { get; set; }
    [JsonIgnore]
    public Action<TraySettingsConfig>? PersistTraySettings { get; set; }
    [JsonIgnore]
    public Action? ShowGatewayCleanupUnavailableWarning { get; set; }

    /// <summary>Checks the prior operation-owned state before a pipeline registry mutation.</summary>
    public GatewayRegistry LoadSetupRegistry()
    {
        var registry = new GatewayRegistry(DataDir, logger: new SetupOpenClawLogger(Logger));
        registry.Load();
        if (ExpectedGatewayRegistry is { } expected &&
            !GatewayRegistry.HasSameSetupAuthority(registry.CapturePersistedSnapshot(), expected))
            throw new InvalidOperationException("The Gateway registry changed outside the setup operation.");
        return registry;
    }

    public void SaveSetupRegistry(GatewayRegistry registry)
    {
        var written = registry.GetSnapshot();
        registry.Save(ExpectedGatewayRegistry);
        if (ExpectedGatewayRegistry is not null)
            ExpectedGatewayRegistry = written;
    }
    public string? OperatorDeviceId { get; set; }
    public string? NodeDeviceId { get; set; }
    internal PendingRequestBaseline? SetupDeviceApprovalBaseline { get; set; }
    internal PendingRequestBaseline? SetupNodeApprovalBaseline { get; set; }
    internal PendingRequestBaseline? CurrentDeviceApprovalBaseline { get; set; }
    internal PendingRequestBaseline? CurrentNodeApprovalBaseline { get; set; }
    public GatewaySelfInfo? ObservedGatewaySelf { get; set; }
    public GatewayCompatibilityException? GatewayCompatibilityFailure { get; set; }
    public string? WindowsTailnetDnsSuffix { get; set; }
    public string? TailscaleDnsName { get; set; }
    public IExternalAuthorizationPresenter? ExternalAuthorizationPresenter { get; set; }
    public IProgress<SetupDetailProgressEvent>? DetailProgress { get; set; }
    public Func<GatewayRecord, CancellationToken, Task<GatewayEndpointProvenance>>?
        EndpointProvenanceProbe { get; set; }
    internal WslViabilityResult? WslViability { get; set; }
    public HostHardwareInfo? LocalAiHardware { get; set; }
    public LocalInferenceEligibilityResult? LocalAiEligibility { get; set; }
    public int? LocalAiPort { get; set; }
    internal LlamaRuntimeInstallResult? LocalAiRuntimeInstall { get; set; }
    internal HuggingFaceModelInstallResult? LocalAiModelInstall { get; set; }
    /// <summary>
    /// Verified additional model assets (a DFlash draft checkpoint and/or
    /// in catalog order. Empty for every recipe
    /// that has neither.
    /// </summary>
    internal ImmutableArray<HuggingFaceAdditionalAssetInstallResult> LocalAiAdditionalModelInstalls { get; set; } =
        ImmutableArray<HuggingFaceAdditionalAssetInstallResult>.Empty;
    internal LocalAiResolvedInstall? LocalAiResolvedInstall { get; set; }
    public string? ResolvedLocalAiModelRef => LocalAiResolvedInstall is { } install
        ? LocalAiGatewayProviderDefinition.BuildPrimaryModel(install)
        : null;
    internal LocalAiResolvedInstall? LocalAiRecoveryOriginalInstall { get; set; }
    internal LocalAiResolvedInstall? LocalAiUpgradeOriginalInstall { get; set; }
    internal bool LocalAiRecoveryProviderTransition { get; set; }
    internal bool LocalAiRecoveryReceiptRollbackAllowed { get; set; }
    internal bool LocalAiManifestCreatedThisRun { get; set; }
    internal ILocalAiRuntime? LocalAiRuntime { get; set; }
    internal HostHardwareInfo? LocalAiGpuBaseline { get; set; }
    internal LlamaServerInferenceVerification? LocalAiInferenceVerification { get; set; }
    internal LocalAiGpuLoadEvidence? LocalAiGpuLoadEvidence { get; set; }
    internal LocalAiGatewayPriorState? LocalAiGatewayPriorState { get; set; }
    internal bool IsUninstalling { get; set; }
    internal bool LocalAiRecoveryStoppedWsl { get; set; }

    // Data directory for gateway registry and identity files
    public string DataDir { get; }
    public string LocalDataDir { get; }

    // WSL PATH prefix using configured user
    public string WslPathPrefix => WslConstants.GetPathPrefix(Config.Wsl.User);

    /// <summary>Creates setup context with its configuration, transaction services, and cancellation source.</summary>
    public SetupContext(
        SetupConfig config,
        SetupLogger logger,
        TransactionJournal journal,
        ICommandRunner commands,
        CancellationToken ct,
        string? dataDir = null,
        string? localDataDir = null,
        IExternalAuthorizationPresenter? externalAuthorizationPresenter = null)
    {
        Config = config;
        Logger = logger;
        Journal = journal;
        Commands = commands;
        CancellationToken = ct;
        ExternalAuthorizationPresenter = externalAuthorizationPresenter;

        DataDir = dataDir ?? ResolveDataDir();
        LocalDataDir = localDataDir ?? ResolveLocalDataDir();

        DistroName = config.DistroName;
        GatewayUrl = config.EffectiveGatewayUrl;
    }

    /// <summary>Resolves the app data directory used for Gateway registry and identity state.</summary>
    public static string ResolveDataDir()
        => Environment.GetEnvironmentVariable("OPENCLAW_TRAY_DATA_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenClawTray");

    /// <summary>Resolves the local app data directory used for Local AI installation state.</summary>
    public static string ResolveLocalDataDir()
    {
        if (Environment.GetEnvironmentVariable("OPENCLAW_TRAY_LOCALAPPDATA_DIR") is { Length: > 0 } localAppDataRoot)
            return Path.Combine(localAppDataRoot, "OpenClawTray");

        // Compatibility alias used by early SetupEngine tests/builds. Unlike
        // LOCALAPPDATA_DIR, this points directly at the OpenClawTray data folder.
        if (Environment.GetEnvironmentVariable("OPENCLAW_TRAY_LOCAL_DATA_DIR") is { Length: > 0 } localDataDir)
            return localDataDir;

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenClawTray");
    }
}
