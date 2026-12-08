// Shared folder editing adapter. Example: await EnsureReadyAsync(), then Select(path).
// ISettingsStore remains the sole policy owner; this service retains only OS context.
using OpenClaw.Shared;
using OpenClaw.Shared.Mxc;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
#if OPENCLAW_TRAY_TESTS
using LocalizationHelper = OpenClawTray.Chat.LocalizationHelper;
#endif

namespace OpenClawTray.Presentation;

/// <summary>One committed policy and OS-context view for a coherent composer render.</summary>
internal sealed class SandboxFolderAccessSnapshot(SettingsData policy, MxcRequestContext context)
{
    public MxcFolderAccess Inspect(string path) => MxcFolderPermissions.Inspect(policy, context, path);
    public IReadOnlyList<MxcFolderAccess> Folders => MxcFolderPermissions.Resolve(policy, context)
        .Where(row => row.Error is null && row.Access is not null).Select(row => Inspect(row.Path)).ToArray();
}

/// <summary>Reads saved folder rules and commits field-scoped edits with policy conflict detection.</summary>
internal sealed class SandboxFolderAccessService
{
    private readonly ISettingsStore _settings;
    private readonly IAppCommands _commands;
    private readonly SandboxStatusStore _status;
    private readonly Func<MxcRequestContext> _capture;
    private readonly Action<string, MxcRequestContext> _validate;
    private Task<MxcRequestContext>? _contextTask;
    private MxcRequestContext? _context;

    public SandboxFolderAccessService(ISettingsStore settings, IAppCommands commands, SandboxStatusStore status,
        Func<MxcRequestContext>? capture = null, Action<string, MxcRequestContext>? validate = null)
    {
        _settings = settings;
        _commands = commands;
        _status = status;
        _capture = capture ?? (() => MxcRequestContext.Capture(SettingsManager.SettingsDirectoryPath));
        _validate = validate ?? MxcFolderPermissions.ValidateEditablePath;
    }

    public bool IsReady => _context is not null;
    public MxcRequestContext? ResolvedContext => _context;
    public bool CanGrant => IsReady && _status.Current.Status == SandboxStatus.Available;
    public string? RequestedRevealPath { get; private set; }
    public event Action? RevealRequested;
    public void RequestReveal(string path)
    {
        RequestedRevealPath = MxcFolderPermissions.NormalizePath(path);
        RevealRequested?.Invoke();
    }
    public void CompleteReveal() => RequestedRevealPath = null;
    public SandboxFolderAccessSnapshot? CaptureSnapshot() => _context is null ? null :
        new(_settings.Current.SandboxFolders.ToData(), _context);
    public event EventHandler<SettingsChangedEventArgs>? Changed
    {
        add => _settings.Changed += value;
        remove => _settings.Changed -= value;
    }

    /// <summary>Captures OS folder identities, without launching or configuring a runtime.</summary>
    public async Task EnsureReadyAsync()
    {
        if (_context is not null) return;
        _contextTask ??= Task.Run(_capture);
        try { _context = await _contextTask; }
        catch
        {
            _contextTask = null;
            throw;
        }
    }

    public IReadOnlyList<MxcFolderAccess> Folders => _context is null ? [] :
        MxcFolderPermissions.Resolve(_settings.Current.SandboxFolders.ToData(), _context)
            .Where(row => row.Error is null && row.Access is not null)
            .Select(row => Inspect(row.Path)).ToArray();

    public MxcFolderAccess Inspect(string path) =>
        MxcFolderPermissions.Inspect(_settings.Current.SandboxFolders.ToData(), Context, path);

    private MxcRequestContext Context => _context ?? throw new InvalidOperationException("Folder context is not ready.");

    public string Describe(MxcFolderAccess folder)
    {
        var access = LocalizationHelper.GetString(folder.Access switch
        {
            SandboxFolderAccess.ReadWrite => "SandboxPage_ReadAmpWrite4.Content",
            SandboxFolderAccess.ReadOnly => "SandboxPage_ReadOnly4.Content",
            _ => "SandboxPage_NoAccess.Content",
        });
        if (!folder.IsProtected && folder.Source is { } source && !MxcFolderPermissions.SamePath(folder.Path, source.Path))
            access = LocalizationHelper.Format("SharedFolders_Inherited", access, source.Path);
        if (folder.Exceptions.Count > 0)
            access += " · " + LocalizationHelper.GetString("SharedFolders_Exceptions");
        return access;
    }

    /// <summary>Picker selection preserves existing restrictions and avoids redundant inherited grants.</summary>
    public MxcFolderAccess Select(string path, out bool changed)
    {
        changed = false;
        _context = _capture();
        var folder = Inspect(path);
        _validate(folder.Path, Context);
        var quarantined = MxcFolderPermissions.Resolve(_settings.Current.SandboxFolders.ToData(), Context)
            .Any(row => row.HasLegacyBlocked && MxcFolderPermissions.SamePath(row.Path, folder.Path));
        if (folder.Source is null && !folder.IsProtected && !quarantined)
        {
            if (!CanGrant) throw new InvalidOperationException(LocalizationHelper.GetString("SharedFolders_RuntimeRequired"));
            changed = SetAccess(path, SandboxFolderAccess.ReadWrite);
        }
        return Inspect(path);
    }

    public bool SetAccess(string path, SandboxFolderAccess access)
    {
        _context = _capture();
        _validate(path, Context);
        var snapshot = _settings.Current;
        var data = snapshot.SandboxFolders.ToData();
        return Commit(snapshot, data, MxcFolderPermissions.SetAccess(data, Context, path, access));
    }

    /// <summary>Revokes the subtree, returning the nested allows removed or neutralized by the committed edit.</summary>
    public IReadOnlyList<string> Revoke(string path, out bool changed)
    {
        _context = _capture();
        _validate(path, Context);
        var snapshot = _settings.Current;
        var data = snapshot.SandboxFolders.ToData();
        var normalized = MxcFolderPermissions.NormalizePath(path);
        var removed = MxcFolderPermissions.Resolve(data, Context)
            .Where(row => row.Error is null && row.Access is SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite)
            .Where(row => !MxcFolderPermissions.SamePath(row.Path, normalized) &&
                SandboxPathRules.Within(row.Path, normalized)).Select(row => row.Path).ToArray();
        var edited = MxcFolderPermissions.RevokeTree(data, Context, normalized);
        changed = Commit(snapshot, data, edited);
        return removed;
    }

    private bool Commit(SettingsSnapshot snapshot, SettingsData before, SettingsData edited)
    {
        if (MxcRequestBuilder.Fingerprint(before) == MxcRequestBuilder.Fingerprint(edited)) return false;
        _settings.Update(null, editor => editor.SetSandboxFolders(snapshot.SystemRunPolicyFingerprint, edited));
        _commands.NotifySettingsSaved();
        return true;
    }

    public static bool IsAllowed(MxcFolderAccess folder) => !folder.IsProtected &&
        folder.Access is SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite;
}
