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
    private readonly Action<string, MxcRequestContext, SandboxFolderAccess?> _validate;
    private readonly object _contextGate = new();
    private Task<MxcRequestContext>? _contextTask;
    private MxcRequestContext? _context;
    private long _contextVersion;

    public SandboxFolderAccessService(ISettingsStore settings, IAppCommands commands, SandboxStatusStore status,
        Func<MxcRequestContext> capture, Action<string, MxcRequestContext, SandboxFolderAccess?>? validate = null)
    {
        _settings = settings;
        _commands = commands;
        _status = status;
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _validate = validate ?? MxcFolderPermissions.ValidateEditablePath;
    }

    public bool IsReady => ResolvedContext is not null;
    public MxcRequestContext? ResolvedContext { get { lock (_contextGate) return _context; } }
    public bool CanGrant => IsReady && _status.Current.Status == SandboxStatus.Available;
    public string PolicyFingerprint => _settings.Current.SystemRunPolicyFingerprint;
    public string? RequestedRevealPath { get; private set; }
    public event Action? RevealRequested;
    public void RequestReveal(string path)
    {
        RequestedRevealPath = MxcFolderPermissions.NormalizePath(path);
        RevealRequested?.Invoke();
    }
    public void CompleteReveal() => RequestedRevealPath = null;
    public SandboxFolderAccessSnapshot? CaptureSnapshot()
    {
        var context = ResolvedContext;
        return context is null ? null : new(_settings.Current.SandboxFolders.ToData(), context);
    }
    public event Action? ContextChanged;
    public event EventHandler<SettingsChangedEventArgs>? Changed
    {
        add => _settings.Changed += value;
        remove => _settings.Changed -= value;
    }

    /// <summary>Captures OS folder identities, without launching or configuring a runtime.</summary>
    public Task EnsureReadyAsync() => EnsureReadyAsync(refresh: false);

    /// <summary>Invalidates cached OS identities and shares the latest capture with all folder surfaces.</summary>
    public Task RefreshAsync() => EnsureReadyAsync(refresh: true);

    private async Task EnsureReadyAsync(bool refresh)
    {
        Task<MxcRequestContext> pending;
        long version;
        lock (_contextGate)
        {
            if (!refresh && _context is not null) return;
            if (refresh) _context = null;
            if (refresh || _contextTask is null)
            {
                ++_contextVersion;
                _contextTask = Task.Run(_capture);
            }
            pending = _contextTask;
            version = _contextVersion;
        }
        if (refresh) ContextChanged?.Invoke();
        MxcRequestContext context;
        try { context = await pending; }
        catch
        {
            lock (_contextGate)
            {
                if (version == _contextVersion)
                {
                    _contextTask = null;
                    throw;
                }
            }
            await EnsureReadyAsync();
            return;
        }
        var published = false;
        lock (_contextGate)
        {
            if (version == _contextVersion && ReferenceEquals(_contextTask, pending))
            {
                _context = context;
                _contextTask = null;
                published = true;
            }
        }
        if (published) ContextChanged?.Invoke();
        else await EnsureReadyAsync();
    }

    public IReadOnlyList<MxcFolderAccess> Folders => CaptureSnapshot()?.Folders ?? [];

    public MxcFolderAccess Inspect(string path) =>
        MxcFolderPermissions.Inspect(_settings.Current.SandboxFolders.ToData(), Context, path);

    private MxcRequestContext Context => ResolvedContext ?? throw new InvalidOperationException("Folder context is not ready.");

    private MxcRequestContext CaptureFreshContext()
    {
        long version;
        lock (_contextGate) { version = ++_contextVersion; _contextTask = null; }
        MxcRequestContext context;
        try { context = _capture(); }
        catch
        {
            var invalidated = false;
            lock (_contextGate)
            {
                if (version == _contextVersion) { _context = null; invalidated = true; }
            }
            if (invalidated) ContextChanged?.Invoke();
            throw;
        }
        var published = false;
        lock (_contextGate)
        {
            if (version == _contextVersion) { _context = context; published = true; }
        }
        if (published) ContextChanged?.Invoke();
        return published ? context : Context;
    }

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
        var context = CaptureFreshContext();
        var snapshot = _settings.Current;
        var data = snapshot.SandboxFolders.ToData();
        var folder = MxcFolderPermissions.Inspect(data, context, path);
        _validate(folder.Path, context, SandboxFolderAccess.ReadWrite);
        var quarantined = MxcFolderPermissions.Resolve(data, context)
            .Any(row => row.HasLegacyBlocked && MxcFolderPermissions.SamePath(row.Path, folder.Path));
        if (folder.Source is null && !folder.IsProtected && !quarantined)
        {
            if (!CanGrant) throw new InvalidOperationException(LocalizationHelper.GetString("SharedFolders_RuntimeRequired"));
            changed = Commit(snapshot, data, MxcFolderPermissions.SetAccess(data, context, path, SandboxFolderAccess.ReadWrite));
        }
        return Inspect(path);
    }

    public bool SetAccess(string path, SandboxFolderAccess access)
    {
        var context = CaptureFreshContext();
        _validate(path, context, access);
        var snapshot = _settings.Current;
        var data = snapshot.SandboxFolders.ToData();
        return Commit(snapshot, data, MxcFolderPermissions.SetAccess(data, context, path, access));
    }

    /// <summary>Revokes the subtree, returning the nested allows removed or neutralized by the committed edit.</summary>
    public IReadOnlyList<string> Revoke(string path, out bool changed)
    {
        var context = CaptureFreshContext();
        var snapshot = _settings.Current;
        var data = snapshot.SandboxFolders.ToData();
        var normalized = MxcFolderPermissions.NormalizePath(path);
        var removed = MxcFolderPermissions.Resolve(data, context)
            .Where(row => row.Error is null && row.Access is SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite)
            .Where(row => !MxcFolderPermissions.SamePath(row.Path, normalized) &&
                SandboxPathRules.Within(row.Path, normalized)).Select(row => row.Path).ToArray();
        var edited = MxcFolderPermissions.RevokeTree(data, context, normalized);
        var boundary = MxcFolderPermissions.Resolve(edited, context).FirstOrDefault(row =>
            MxcFolderPermissions.SamePath(row.Path, normalized));
        _validate(normalized, context, boundary?.Access);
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
