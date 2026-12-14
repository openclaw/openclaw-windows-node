// Shared folder workflow. Example: await PickAsync() saves access without changing the draft.
using OpenClaw.Shared;
using OpenClaw.Shared.Mxc;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClawTray.Chat;

/// <summary>Owns the picker/save outcome, never the shared policy or chat send operation.</summary>
internal sealed class ChatFolderAccessController : IDisposable
{
    private readonly SandboxFolderAccessService _folders;
    private readonly ChatComposerViewModel _draft;
    private readonly ChatComposerHostActions _host;
    private readonly IUiDispatcher _dispatcher;
    private readonly ChatFolderRailState _rail;
    private string _policyFingerprint;
    private bool _disposed;
    public bool Busy { get; private set; }
    public string Notice { get; private set; } = "";
    public bool HasError { get; private set; }
    public event Action? Changed;
    public SandboxFolderAccessService Folders => _folders;
    public string? UpdatedPath { get; private set; }
    public long Revision { get; private set; }
    public bool FoldersExpanded => _rail.Expanded;
    public bool CanGrant => _folders.CanGrant && _draft.SandboxStatus == SandboxStatus.Available;
    public bool CanPick => !Busy && CanGrant && _host.FolderPickerRequest is not null;
    public bool CanOpenSettings => _host.SandboxSettingsNavigation is not null;
    public bool CanOpenSystemTools => !Busy && _host.SystemToolsSettingsNavigation is not null;
    public bool CanRevoke => !Busy && _host.ConfirmFolderAccessRemovalAsync is not null;

    public ChatFolderAccessController(SandboxFolderAccessService folders, ChatComposerViewModel draft,
        ChatComposerHostActions host, IUiDispatcher dispatcher, ChatFolderRailState? rail = null)
    {
        _folders = folders; _draft = draft; _host = host; _dispatcher = dispatcher;
        _rail = rail ?? new();
        _policyFingerprint = folders.PolicyFingerprint;
        _rail.Changed += Notify;
        folders.Changed += OnPolicyChanged;
        folders.ContextChanged += Notify;
    }

    private void OnPolicyChanged(object? sender, SettingsChangedEventArgs args)
    {
        if (_policyFingerprint != args.Snapshot.SystemRunPolicyFingerprint)
        {
            _policyFingerprint = args.Snapshot.SystemRunPolicyFingerprint;
            UpdatedPath = null;
            if (!HasError) Notice = "";
        }
        Notify();
    }
    private void Notify()
    {
        if (_disposed) return;
        void Publish() { if (!_disposed) { ++Revision; Changed?.Invoke(); } }
        if (_dispatcher.HasThreadAccess) Publish();
        else _dispatcher.TryEnqueue(Publish);
    }

    public void SetFoldersExpanded(bool expanded)
    {
        if (!_disposed) _rail.SetExpanded(expanded);
    }

    public Task InitializeAsync() => RunAsync(() => _folders.EnsureReadyAsync());

    public Task PickAsync()
    {
        if (!CanPick) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            var path = await _host.FolderPickerRequest!();
            if (path is null || _disposed) return;
            if (!CanGrant)
                throw new InvalidOperationException(LocalizationHelper.GetString("SharedFolders_RuntimeRequired"));
            var access = _folders.Select(path, out var changed);
            if (_disposed) return;
            if (changed) ShowUpdated(access.Path);
        });
    }

    public Task RevokeAsync(string path) => RunAsync(async () =>
    {
        if (_host.ConfirmFolderAccessRemovalAsync is null)
            throw new InvalidOperationException(LocalizationHelper.GetString("SharedFolders_ConfirmationRequired"));
        if (!await _host.ConfirmFolderAccessRemovalAsync(path) || _disposed) return;
        var removed = _folders.Revoke(path, out var changed);
        if (changed) ShowUpdated(MxcFolderPermissions.NormalizePath(path));
        if (changed)
            Notice = LocalizationHelper.GetString("SharedFolders_Revoked") +
                (removed.Count == 0 ? "" : "\n" + LocalizationHelper.Format("SharedFolders_Removed", string.Join("\n", removed)));
    });

    private void ShowUpdated(string path)
    {
        HasError = false;
        Notice = "";
        UpdatedPath = path;
    }

    public void OpenSettings(string? path = null)
    {
        if (path is not null) _folders.RequestReveal(path);
        _host.SandboxSettingsNavigation?.Invoke();
        if (_host.SandboxSettingsNavigation is not null &&
            (path is null || string.Equals(path, UpdatedPath, StringComparison.OrdinalIgnoreCase)))
        {
            UpdatedPath = null;
            if (!HasError) Notice = "";
            Notify();
        }
    }

    public Task OpenSystemToolsAsync() => RunAsync(async () =>
    {
        if (_host.SystemToolsSettingsNavigation is not { } navigate)
            throw new InvalidOperationException(LocalizationHelper.GetString("SharedFolders_SettingsUnavailable"));
        await navigate();
    });

    private async Task RunAsync(Func<Task> action)
    {
        if (Busy || _disposed) return;
        Busy = true; Notify();
        try { await action(); }
        catch (Exception ex)
        {
            Logger.Warn($"Folder permission operation failed ({ex.GetType().Name}).");
            HasError = true;
            Notice = LocalizationHelper.Format("SharedFolders_Failed", ex.Message);
        }
        finally { Busy = false; Notify(); }
    }

    public void Dispose()
    {
        _disposed = true;
        _rail.Changed -= Notify;
        _folders.Changed -= OnPolicyChanged;
        _folders.ContextChanged -= Notify;
        Changed = null;
    }
}

/// <summary>App-session disclosure preference, shared by factory-created composers without saving policy.</summary>
internal sealed class ChatFolderRailState
{
    public bool Expanded { get; private set; } = true;
    public event Action? Changed;
    public void SetExpanded(bool expanded)
    {
        if (Expanded == expanded) return;
        Expanded = expanded;
        Changed?.Invoke();
    }
}
