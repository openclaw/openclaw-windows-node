using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Shared;
using OpenClaw.Shared.Sessions;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace OpenClawTray.Windows;

/// <summary>
/// Owns the workspace sidebar session context menu: one shared <see cref="MenuFlyout"/>
/// repopulated on open (target row read from the item's <c>Tag</c>), plus the rename /
/// confirm dialogs and gateway dispatch for every action. <see cref="WorkspaceWindow"/>
/// supplies the row lookups, fork/create dispatch, navigation, and status surfaces.
/// </summary>
internal sealed class WorkspaceSessionMenuController
{
    private readonly Func<IOperatorGatewayClient?> _client;
    private readonly Func<string, SessionInfo?> _findSession;
    private readonly Func<IReadOnlyList<SessionInfo>> _activeSessions;
    private readonly Func<XamlRoot?> _xamlRoot;
    private readonly Func<IntPtr> _hwnd;
    private readonly Func<SessionCreateRequest, Task> _forkSession;
    private readonly Action<string> _leaveSession;
    private readonly Action<string, InfoBarSeverity> _showMessage;
    private readonly Action<string, Exception> _reportError;
    private readonly Func<bool> _canMutate;
    private readonly Action _mutationBlocked;
    private readonly Action<string, Func<Task>>? _showArchiveUndo;
    private readonly Action _clearArchiveUndo;
    private readonly AppNotificationService? _archiveNotifications;
    private PendingArchiveUndo? _pendingArchiveUndo;
    private bool _dialogOpen;

    public WorkspaceSessionMenuController(
        Func<IOperatorGatewayClient?> client,
        Func<string, SessionInfo?> findSession,
        Func<IReadOnlyList<SessionInfo>> activeSessions,
        Func<XamlRoot?> xamlRoot,
        Func<IntPtr> hwnd,
        Func<SessionCreateRequest, Task> forkSession,
        Action<string> leaveSession,
        Action<string, InfoBarSeverity> showMessage,
        Action<string, Exception> reportError,
        Func<bool>? canMutate = null,
        Action? mutationBlocked = null,
        Action<string, Func<Task>>? showArchiveUndo = null,
        Action? clearArchiveUndo = null,
        AppNotificationService? archiveNotifications = null)
    {
        _client = client;
        _findSession = findSession;
        _activeSessions = activeSessions;
        _xamlRoot = xamlRoot;
        _hwnd = hwnd;
        _forkSession = forkSession;
        _leaveSession = leaveSession;
        _showMessage = showMessage;
        _reportError = reportError;
        _canMutate = canMutate ?? (() => true);
        _mutationBlocked = mutationBlocked ?? (() => { });
        _showArchiveUndo = showArchiveUndo;
        _clearArchiveUndo = clearArchiveUndo ?? (() => { });
        if (showArchiveUndo is not null) ArgumentNullException.ThrowIfNull(archiveNotifications);
        _archiveNotifications = archiveNotifications;
        Flyout.Opening += OnFlyoutOpening;
    }

    public MenuFlyout Flyout { get; } = new();

    /// <summary>Per-row flyout: captures the row, so no target lookup is needed.</summary>
    public MenuFlyout CreateFlyout(WorkspaceSession session)
    {
        var flyout = new MenuFlyout();
        flyout.Opening += (_, _) => Populate(flyout, session);
        return flyout;
    }

    internal IReadOnlyList<WorkspaceSessionMenuEntry> BuildRowActions(WorkspaceSession session)
    {
        var client = _client();
        if (client is null || !HasRowWriteAccess(client) || !_canMutate())
            return [];
        var info = _findSession(session.Key);
        var mainState = SessionActionPlanner.ResolveMainState(
            session.Key,
            rowIsMain: info?.IsMain,
            mainSessionKey: client.MainSessionKey,
            sessions: _activeSessions());
        return WorkspaceSessionMenu.BuildRowActions(new WorkspaceSessionMenuState(
            session.IsPinned,
            session.IsUnread,
            session.IsArchived,
            !string.IsNullOrWhiteSpace(info?.SessionId),
            mainState,
            true));
    }

    internal Task ExecuteRowActionAsync(WorkspaceSessionMenuAction action, WorkspaceSession session)
    {
        var client = _client();
        if (client is { IsConnectedToGateway: true } && !HasRowWriteAccess(client))
        {
            _showMessage(LocalizationHelper.GetString("SessionsHub_ReadOnlyBody"), InfoBarSeverity.Warning);
            return Task.CompletedTask;
        }
        return RunAsync(action, session, _findSession(session.Key));
    }

    private static bool HasRowWriteAccess(IOperatorGatewayClient client) =>
        new SessionsHubPermissions(client.IsConnectedToGateway, client.GrantedOperatorScopes, client.AdvertisedServerMethods).CanWrite;

    internal bool OffersArchiveUndo(string key) =>
        _pendingArchiveUndo is { Started: false } undo && undo.Session.Key == key;

    internal void ClearPendingArchiveUndo()
    {
        _pendingArchiveUndo = null;
        _clearArchiveUndo();
    }

    /// <summary>
    /// Background read acknowledgement uses the same acceptance contract, but
    /// reports failure to diagnostics rather than producing a user-action toast.
    /// </summary>
    public async Task AcknowledgeReadAsync(SessionInfo session)
    {
        var client = _client();
        if (!session.Unread || client is not { IsConnectedToGateway: true })
            return;
        var operation = new WorkspaceSessionOperation(client, _client);
        try
        {
            await operation.PatchAsync(session.Key, WorkspaceSessionMenu.ReadAcknowledgementPatch(session.MarkedUnreadAt));
            await RefreshAsync(operation);
        }
        catch (Exception ex)
        {
            new AppLogger().Warn($"[Workspace] Read acknowledgement failed ({ex.GetType().Name}). Unread state will be reconciled on refresh.");
        }
    }

    private void OnFlyoutOpening(object? sender, object e)
    {
        if ((Flyout.Target as FrameworkElement)?.Tag is not WorkspaceSession session)
        {
            Flyout.Hide();
            return;
        }

        Populate(Flyout, session);
    }

    private void Populate(MenuFlyout flyout, WorkspaceSession session)
    {
        flyout.Items.Clear();
        var info = _findSession(session.Key);
        var client = _client();
        var mainState = SessionActionPlanner.ResolveMainState(
            session.Key,
            rowIsMain: info?.IsMain,
            mainSessionKey: client?.MainSessionKey,
            sessions: _activeSessions());
        var state = new WorkspaceSessionMenuState(
            session.IsPinned, session.IsUnread, session.IsArchived,
            !string.IsNullOrWhiteSpace(info?.SessionId), mainState,
            client is { IsConnectedToGateway: true });

        if (info?.UpdatedAt is { } updatedAt)
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = LocalizationHelper.Format(
                    "WorkspaceShell_SessionMenu_LastActiveFormat", ModelFormatting.FormatAge(updatedAt)),
                IsEnabled = false,
            });

        foreach (var entry in WorkspaceSessionMenu.Build(state))
            flyout.Items.Add(Render(entry, session, info));
    }

    private MenuFlyoutItemBase Render(
        WorkspaceSessionMenuEntry entry, WorkspaceSession session, SessionInfo? info)
    {
        if (entry.Kind == WorkspaceSessionMenuEntryKind.Separator)
            return new MenuFlyoutSeparator();
        if (entry.Kind == WorkspaceSessionMenuEntryKind.SubMenu)
        {
            var sub = new MenuFlyoutSubItem
            {
                Text = WorkspaceWindow.Text(entry.LabelKey),
                Icon = entry.Icon == WorkspaceSessionMenuIcon.None
                    ? null
                    : FluentIconCatalog.Build(IconGlyph(entry.Icon)),
                AccessKey = entry.AccessKey,
                IsEnabled = entry.IsEnabled,
            };
            AutomationProperties.SetAutomationId(sub, "WorkspaceSessionMenuCopy");
            foreach (var child in entry.Children ?? [])
                sub.Items.Add(Render(child, session, info));
            return sub;
        }

        var item = new MenuFlyoutItem
        {
            Text = WorkspaceWindow.Text(entry.LabelKey),
            Icon = entry.Icon == WorkspaceSessionMenuIcon.None
                ? null
                : FluentIconCatalog.Build(IconGlyph(entry.Icon)),
            AccessKey = entry.AccessKey,
            IsEnabled = entry.IsEnabled && (!IsMutation(entry.Action) || _canMutate()),
        };
        AutomationProperties.SetAutomationId(item, $"WorkspaceSessionMenu{entry.Action}");
        if (entry.IsDestructive)
        {
            var critical = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
            item.Foreground = critical;
            if (item.Icon is FontIcon icon)
                icon.Foreground = critical;
        }
        item.Click += (_, _) => AsyncEventHandlerGuard.Run(
            () => RunAsync(entry.Action, session, info),
            new AppLogger(),
            nameof(RunAsync));
        return item;
    }

    private static string IconGlyph(WorkspaceSessionMenuIcon icon) => icon switch
    {
        WorkspaceSessionMenuIcon.Pin => FluentIconCatalog.Pin,
        WorkspaceSessionMenuIcon.Unpin => FluentIconCatalog.Unpin,
        WorkspaceSessionMenuIcon.Rename => FluentIconCatalog.Rename,
        WorkspaceSessionMenuIcon.MarkUnread => FluentIconCatalog.MarkUnread,
        WorkspaceSessionMenuIcon.MarkRead => FluentIconCatalog.MarkRead,
        WorkspaceSessionMenuIcon.Archive => FluentIconCatalog.Archive,
        WorkspaceSessionMenuIcon.Unarchive => FluentIconCatalog.Unarchive,
        WorkspaceSessionMenuIcon.Fork => FluentIconCatalog.Fork,
        WorkspaceSessionMenuIcon.Copy => FluentIconCatalog.Copy,
        WorkspaceSessionMenuIcon.Reset => FluentIconCatalog.Reset,
        WorkspaceSessionMenuIcon.Compact => FluentIconCatalog.Compact,
        WorkspaceSessionMenuIcon.Export => FluentIconCatalog.Export,
        WorkspaceSessionMenuIcon.Delete => FluentIconCatalog.Delete,
        _ => FluentIconCatalog.Copy,
    };

    /// <summary>
    /// Runs one shared session-menu action outside this controller's own flyout
    /// (the Settings Sessions page), so both surfaces use the same dialogs, guards and wording.
    /// </summary>
    internal Task ExecuteAsync(WorkspaceSessionMenuAction action, WorkspaceSession session, SessionInfo? info) =>
        RunAsync(action, session, info);

    private async Task RunAsync(WorkspaceSessionMenuAction action, WorkspaceSession session, SessionInfo? info)
    {
        try
        {
            await RunActionAsync(action, session, info);
        }
        catch (WorkspaceSessionConnectionChangedException)
        {
            _showMessage(WorkspaceWindow.Text("SessionConnectionChanged"), InfoBarSeverity.Error);
        }
        catch (TimeoutException)
        {
            _showMessage(WorkspaceWindow.Text("SessionActionTimedOut"), InfoBarSeverity.Error);
        }
        catch (Exception ex)
        {
            _reportError($"session-{action}", ex);
        }
    }

    private async Task RunActionAsync(WorkspaceSessionMenuAction action, WorkspaceSession session, SessionInfo? info)
    {
        var client = _client();
        if (client is not { IsConnectedToGateway: true } &&
            action is not (WorkspaceSessionMenuAction.CopyKey or WorkspaceSessionMenuAction.CopySessionId))
        {
            _showMessage(WorkspaceWindow.Text("ConnectionRequired"), InfoBarSeverity.Error);
            return;
        }
        if (IsMutation(action) && !EnsureMutationAllowed())
            return;

        var operation = client is null ? null : new WorkspaceSessionOperation(client, _client);
        switch (action)
        {
            case WorkspaceSessionMenuAction.TogglePin:
                await PatchAsync(operation!, session.Key, new SessionPatch { Pinned = !session.IsPinned });
                break;
            case WorkspaceSessionMenuAction.ToggleUnread:
                await PatchAsync(operation!, session.Key, new SessionPatch { Unread = !session.IsUnread });
                break;
            case WorkspaceSessionMenuAction.ToggleArchive:
                await ToggleArchiveAsync(operation!, session, info);
                break;
            case WorkspaceSessionMenuAction.Rename:
                await RenameAsync(operation!, session, info);
                break;
            case WorkspaceSessionMenuAction.Fork:
                await _forkSession(WorkspaceSessionMenu.ForkRequest(
                    info ?? new SessionInfo { Key = session.Key }));
                break;
            case WorkspaceSessionMenuAction.CopyKey:
                CopyToClipboard(session.Key, "CopyFailed");
                break;
            case WorkspaceSessionMenuAction.CopySessionId:
                CopyToClipboard(info?.SessionId ?? "", "CopyFailed");
                break;
            case WorkspaceSessionMenuAction.CopyMarkdown:
                await CopyMarkdownAsync(client!, session);
                break;
            case WorkspaceSessionMenuAction.Reset:
                await RunLifecycleAsync(operation!, SessionActionKind.Reset, session, info);
                break;
            case WorkspaceSessionMenuAction.Compact:
                await RunLifecycleAsync(operation!, SessionActionKind.Compact, session, info);
                break;
            case WorkspaceSessionMenuAction.Delete:
                await RunLifecycleAsync(operation!, SessionActionKind.Delete, session, info);
                break;
            case WorkspaceSessionMenuAction.ExportTranscript:
                await ExportTranscriptAsync(client!, session);
                break;
        }
    }

    private async Task ToggleArchiveAsync(WorkspaceSessionOperation operation, WorkspaceSession session, SessionInfo? info)
    {
        operation.RequireCurrent();
        if (!session.IsArchived)
        {
            // Archiving the open conversation must navigate away before the row
            // disappears; the main session can never be archived.
            var mainState = SessionActionPlanner.ResolveMainState(
                session.Key,
                rowIsMain: info?.IsMain,
                mainSessionKey: operation.Client.MainSessionKey,
                sessions: _activeSessions());
            if (!WorkspaceSessionMenu.CanArchiveOrDelete(mainState))
            {
                _showMessage(
                    mainState == SessionMainState.Unknown
                        ? "Session identity is still loading. Try again after sessions refresh."
                        : "The main session can't be archived. Reset it instead to start fresh.",
                    InfoBarSeverity.Informational);
                return;
            }
        }
        if (!EnsureMutationAllowed())
            return;
        await operation.PatchAsync(session.Key, WorkspaceSessionMenu.ArchivePatch(!session.IsArchived, info?.SessionId));
        if (!session.IsArchived)
        {
            _leaveSession(session.Key);
            if (_showArchiveUndo is not null)
            {
                var undo = new PendingArchiveUndo(session, info, operation);
                _pendingArchiveUndo = undo;
                _showArchiveUndo(
                    LocalizationHelper.Format("SessionsHub_ArchivedFormat", session.Title),
                    () => UndoArchiveAsync(undo));
            }
        }
        await RefreshAsync(operation);
    }

    private async Task UndoArchiveAsync(PendingArchiveUndo undo)
    {
        if (!ReferenceEquals(_pendingArchiveUndo, undo) || undo.Started)
            return;

        undo.Started = true;
        _clearArchiveUndo();
        bool OwnsNotice() => ReferenceEquals(_pendingArchiveUndo, undo);
        try
        {
            if (!EnsureMutationAllowed())
                return;
            undo.Operation.RequireCurrent();
            if (!HasRowWriteAccess(undo.Operation.Client))
            {
                _showMessage(LocalizationHelper.GetString("SessionsHub_ReadOnlyBody"), InfoBarSeverity.Warning);
                return;
            }
            var patch = WorkspaceSessionMenu.ArchivePatch(false, undo.Info?.SessionId);
            if (undo.Session.IsPinned)
                patch.Pinned = true;
            await undo.Operation.PatchAsync(undo.Session.Key, patch);
            if (OwnsNotice())
                _showMessage(LocalizationHelper.Format("SessionsHub_UnarchivedFormat", undo.Session.Title),
                    InfoBarSeverity.Success);
            await RefreshAsync(undo.Operation);
        }
        catch (Exception ex)
        {
            if (!OwnsNotice())
            {
                new AppLogger().Warn($"[Workspace] Superseded archive Undo was not confirmed ({ex.GetType().Name}).");
                // Use the in-app Inbox, not the shared banner that may now hold another session's Undo.
                // Never attach an old gateway's session title or its raw error to a new connection.
                var current = undo.Operation.IsCurrent;
                _archiveNotifications!.Show(new AppNotification
                {
                    Source = "workspace",
                    Title = current ? undo.Session.Title : LocalizationHelper.GetString("SessionsHub_Undo"),
                    Message = !current || ex is WorkspaceSessionConnectionChangedException ? WorkspaceWindow.Text("SessionConnectionChanged")
                        : ex is TimeoutException ? WorkspaceWindow.Text("SessionActionTimedOut")
                        : LocalizationHelper.GetString("SessionsHub_UndoFailed"),
                    Severity = AppNotificationSeverity.Error,
                });
            }
            else if (ex is WorkspaceSessionConnectionChangedException or TimeoutException)
                _showMessage(WorkspaceWindow.Text(ex is TimeoutException ? "SessionActionTimedOut" : "SessionConnectionChanged"),
                    InfoBarSeverity.Error);
            else
                _reportError("session-archive-undo", ex);
        }
        finally
        {
            if (OwnsNotice()) ClearPendingArchiveUndo();
        }
    }

    private async Task PatchAsync(WorkspaceSessionOperation operation, string key, SessionPatch patch)
    {
        if (!EnsureMutationAllowed())
            return;
        await operation.PatchAsync(key, patch);
        await RefreshAsync(operation);
    }

    private async Task RefreshAsync(WorkspaceSessionOperation operation)
    {
        if (!operation.IsCurrent)
            return;
        try
        {
            await operation.Client.RequestSessionsAsync();
        }
        catch (Exception ex)
        {
            // Acceptance already happened; a refresh error must not be reported as a rejected mutation.
            new AppLogger().Warn($"[Workspace] Session mutation accepted, but refresh failed ({ex.GetType().Name}).");
        }
    }

    private async Task RenameAsync(WorkspaceSessionOperation operation, WorkspaceSession session, SessionInfo? info)
    {
        if (_dialogOpen || _xamlRoot() is not { } xamlRoot)
            return;
        _dialogOpen = true;
        try
        {
            var input = new TextBox
            {
                // Seed only with an explicit label; blank clears to the derived title.
                Text = info?.Label ?? string.Empty,
                PlaceholderText = session.Title,
                MaxLength = 512,
                AcceptsReturn = false,
                SelectionStart = 0,
            };
            input.Loaded += (_, _) =>
            {
                input.Focus(FocusState.Programmatic);
                input.SelectAll();
            };

            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock
            {
                Text = WorkspaceWindow.Text("SessionRename_Body"),
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(input);

            var dialog = new ContentDialog
            {
                Title = WorkspaceWindow.Text("SessionRename_Title"),
                Content = content,
                PrimaryButtonText = WorkspaceWindow.Text("SessionRename_Save"),
                CloseButtonText = LocalizationHelper.GetString("SessionActionPrompt_CancelLabel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await PatchAsync(operation, session.Key, WorkspaceSessionMenu.RenamePatch(input.Text));
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void CopyToClipboard(string text, string failureKey)
    {
        try
        {
            ClipboardHelper.CopyText(text);
        }
        catch (Exception)
        {
            _showMessage(WorkspaceWindow.Text(failureKey), InfoBarSeverity.Error);
        }
    }

    private async Task CopyMarkdownAsync(IOperatorGatewayClient client, WorkspaceSession session)
    {
        ChatHistoryInfo history;
        try
        {
            history = await client.RequestChatHistoryAsync(session.Key);
        }
        catch (NotSupportedException)
        {
            _showMessage(WorkspaceWindow.Text("HistoryUnsupported"), InfoBarSeverity.Informational);
            return;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("unknown method", StringComparison.OrdinalIgnoreCase))
        {
            _showMessage(WorkspaceWindow.Text("HistoryUnsupported"), InfoBarSeverity.Informational);
            return;
        }
        catch (Exception ex)
        {
            _reportError("copy-markdown", ex);
            return;
        }

        var markdown = SessionTranscriptFormatter.FormatMarkdown(history, session.Title);
        if (markdown is null)
        {
            _showMessage(WorkspaceWindow.Text("CopyEmpty"), InfoBarSeverity.Informational);
            return;
        }
        CopyToClipboard(markdown, "CopyFailed");
    }

    private async Task RunLifecycleAsync(
        WorkspaceSessionOperation operation, SessionActionKind kind, WorkspaceSession session, SessionInfo? info)
    {
        operation.RequireCurrent();
        var client = operation.Client;
        var mainState = SessionActionPlanner.ResolveMainState(
            session.Key,
            rowIsMain: info?.IsMain,
            mainSessionKey: client.MainSessionKey,
            sessions: _activeSessions());
        if (!SessionActionPlanner.IsAllowed(kind, mainState, out var blockedReason))
        {
            _showMessage(blockedReason ?? WorkspaceWindow.Text("SessionActionFailed"), InfoBarSeverity.Informational);
            return;
        }

        var prompt = SessionActionPlanner.BuildPrompt(kind, session.Key, session.Title, mainState == SessionMainState.Main);
        if (prompt is not null && !await ConfirmAsync(prompt))
            return;
        operation.RequireCurrent();
        if (!EnsureMutationAllowed())
            return;

        if (kind == SessionActionKind.Delete)
        {
            // Re-resolve: the row may have changed identity while the dialog was open.
            var latestState = SessionActionPlanner.ResolveMainState(
                session.Key,
                rowIsMain: _findSession(session.Key)?.IsMain,
                mainSessionKey: client.MainSessionKey,
                sessions: _activeSessions());
            if (!SessionActionPlanner.IsAllowed(kind, latestState, out blockedReason))
            {
                _showMessage(blockedReason ?? WorkspaceWindow.Text("SessionActionFailed"), InfoBarSeverity.Informational);
                return;
            }
        }

        if (kind == SessionActionKind.Delete)
        {
            await operation.DeleteAsync(session.Key);
            _leaveSession(session.Key);
            await RefreshAsync(operation);
        }
        else
        {
            var sent = kind switch
            {
                SessionActionKind.Reset => await client.ResetSessionAsync(session.Key),
                SessionActionKind.Compact => await client.CompactSessionAsync(session.Key),
                _ => true,
            };
            if (!sent)
            {
                _showMessage(WorkspaceWindow.Text("SessionActionFailed"), InfoBarSeverity.Error);
                return;
            }
        }
    }

    private bool EnsureMutationAllowed()
    {
        if (_canMutate())
            return true;
        _mutationBlocked();
        return false;
    }

    private static bool IsMutation(WorkspaceSessionMenuAction action) => action is
        WorkspaceSessionMenuAction.TogglePin or WorkspaceSessionMenuAction.Rename or WorkspaceSessionMenuAction.ToggleUnread
        or WorkspaceSessionMenuAction.ToggleArchive or WorkspaceSessionMenuAction.Fork or WorkspaceSessionMenuAction.Reset
        or WorkspaceSessionMenuAction.Compact or WorkspaceSessionMenuAction.Delete;

    private async Task<bool> ConfirmAsync(SessionActionPrompt prompt)
    {
        if (_xamlRoot() is not { } xamlRoot)
            return false;
        var localizedPrompt = SessionActionPromptLocalizer.Localize(prompt);
        var dialog = new ContentDialog
        {
            Title = localizedPrompt.Title,
            Content = localizedPrompt.Body,
            PrimaryButtonText = localizedPrompt.ConfirmLabel,
            CloseButtonText = LocalizationHelper.GetString("SessionActionPrompt_CancelLabel"),
            DefaultButton = ContentDialogButton.None,
            XamlRoot = xamlRoot,
        };
        if (localizedPrompt.IsDestructive)
            dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ExportTranscriptAsync(IOperatorGatewayClient client, WorkspaceSession session)
    {
        var hwnd = _hwnd();
        if (hwnd == IntPtr.Zero)
        {
            _showMessage(WorkspaceWindow.Text("ExportEmpty"), InfoBarSeverity.Informational);
            return;
        }

        ChatHistoryInfo history;
        try
        {
            history = await client.RequestChatHistoryAsync(session.Key);
        }
        catch (NotSupportedException)
        {
            _showMessage(WorkspaceWindow.Text("HistoryUnsupported"), InfoBarSeverity.Informational);
            return;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("unknown method", StringComparison.OrdinalIgnoreCase))
        {
            _showMessage(WorkspaceWindow.Text("HistoryUnsupported"), InfoBarSeverity.Informational);
            return;
        }
        catch (Exception ex)
        {
            _reportError("export-transcript", ex);
            return;
        }

        if (history.Messages.Count == 0)
        {
            _showMessage(WorkspaceWindow.Text("ExportEmpty"), InfoBarSeverity.Informational);
            return;
        }

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.Desktop,
                SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(
                    SessionTranscriptFormatter.SuggestFileName(session.Key)),
            };
            picker.FileTypeChoices.Add("Text file", new List<string> { ".txt" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSaveFileAsync();
            if (file == null) return; // user cancelled

            await FileIO.WriteTextAsync(file, SessionTranscriptFormatter.Format(history));
            _showMessage(
                LocalizationHelper.Format("WorkspaceShell_ExportDone", history.Messages.Count, file.Name),
                InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _reportError("export-transcript", ex);
        }

    }

    private sealed record PendingArchiveUndo(
        WorkspaceSession Session,
        SessionInfo? Info,
        WorkspaceSessionOperation Operation)
    {
        public bool Started { get; set; }
    }
}
