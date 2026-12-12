// Composer folder workflow. Example: await PickAsync() saves before appending to the captured draft.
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
    private readonly TimeProvider _clock;
    private ITimer? _noticeTimer;
    private long _noticeVersion;
    internal static readonly TimeSpan UpdatedNoticeDuration =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_FOLDER_UPDATED_NOTICE_SECONDS"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(12);
    private bool _disposed;
    public bool Busy { get; private set; }
    public string Notice { get; private set; } = "";
    public bool HasError { get; private set; }
    public event Action? Changed;
    public SandboxFolderAccessService Folders => _folders;
    public string? UpdatedPath { get; private set; }
    public bool CanGrant => _folders.CanGrant && _draft.SandboxStatus == SandboxStatus.Available;
    public bool CanPick => !Busy && CanGrant && _host.FolderPickerRequest is not null;
    public bool CanOpenSettings => _host.SandboxSettingsNavigation is not null;
    public bool CanOpenSystemTools => !Busy && _host.SystemToolsSettingsNavigation is not null;
    public bool CanRevoke => !Busy && _host.ConfirmFolderAccessRemovalAsync is not null;

    public ChatFolderAccessController(SandboxFolderAccessService folders, ChatComposerViewModel draft,
        ChatComposerHostActions host, IUiDispatcher dispatcher, TimeProvider? clock = null)
    {
        _folders = folders; _draft = draft; _host = host; _dispatcher = dispatcher;
        _clock = clock ?? TimeProvider.System;
        folders.Changed += OnPolicyChanged;
        folders.ContextChanged += Notify;
    }

    private void OnPolicyChanged(object? sender, SettingsChangedEventArgs args)
    {
        ClearNotice();
        Notify();
    }
    private void Notify()
    {
        if (_disposed) return;
        if (_dispatcher.HasThreadAccess) Changed?.Invoke();
        else _dispatcher.TryEnqueue(() => { if (!_disposed) Changed?.Invoke(); });
    }

    public Task InitializeAsync() => RunAsync(() => _folders.EnsureReadyAsync());

    public Task PickAsync()
    {
        if (!CanPick) return Task.CompletedTask;
        var append = _draft.CreateFolderReferenceAppender();
        return RunAsync(async () =>
        {
            var path = await _host.FolderPickerRequest!();
            if (path is null || _disposed) return;
            if (!CanGrant)
                throw new InvalidOperationException(LocalizationHelper.GetString("SharedFolders_RuntimeRequired"));
            var access = _folders.Select(path, out var changed);
            if (_disposed) return;
            append(access.Path);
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
        Notice = !changed ? "" : LocalizationHelper.GetString("SharedFolders_Revoked") +
            (removed.Count == 0 ? "" : "\n" + LocalizationHelper.Format("SharedFolders_Removed", string.Join("\n", removed)));
    });

    private void ClearNotice()
    {
        ++_noticeVersion;
        _noticeTimer?.Dispose();
        _noticeTimer = null;
        Notice = "";
        UpdatedPath = null;
    }

    private void ShowUpdated(string path)
    {
        ClearNotice();
        UpdatedPath = path;
        var version = _noticeVersion;
        _noticeTimer = _clock.CreateTimer(_ =>
        {
            void Expire()
            {
                if (_disposed || version != _noticeVersion) return;
                ClearNotice();
                Notify();
            }
            if (_dispatcher.HasThreadAccess) Expire();
            else _dispatcher.TryEnqueue(Expire);
        }, null, UpdatedNoticeDuration, Timeout.InfiniteTimeSpan);
    }

    public void IncludeInMessage(string path) => _draft.CreateFolderReferenceAppender()(path);
    public void RemoveFromMessage(string path) => _draft.RemoveFolderReference(path);
    public void OpenSettings(string? path = null)
    {
        if (path is not null) _folders.RequestReveal(path);
        _host.SandboxSettingsNavigation?.Invoke();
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
        Busy = true; HasError = false; ClearNotice(); Notify();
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
        ClearNotice();
        _folders.Changed -= OnPolicyChanged;
        _folders.ContextChanged -= Notify;
        Changed = null;
    }
}
