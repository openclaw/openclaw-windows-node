using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Reactor.Wrappers;
using Microsoft.Web.WebView2.Core;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
using Windows.System;

namespace OpenClawTray.Chat;

internal sealed class ChatBrowserWebHost : ContentControl
{
    private sealed class BrowserTab
    {
        internal required ChatBrowserTab Model { get; set; }
        internal required WebView2 View { get; init; }
        internal required TabViewItem Item { get; init; }
        internal TaskCompletionSource<CoreWebView2>? NewWindowCoreReady { get; init; }
        internal CancellationTokenSource Initialization { get; } = new();
        internal string? RequestedUri { get; set; }
        internal Uri? PendingUri { get; set; }
        internal ulong? PendingNavigationId { get; set; }
        internal string? AddressSubmissionText { get; set; }
        internal string? AddressSubmissionTargetUri { get; set; }
        internal ulong? AddressNavigationId { get; set; }
        internal bool InitializationStarted { get; set; }
        internal bool AwaitingWindowAssignment { get; set; }
        internal bool IsClosed { get; set; }
    }

    private const string PopupCoreReadyTimeoutEnvironmentVariable = "OPENCLAW_CHAT_BROWSER_POPUP_READY_TIMEOUT_MS";
    private const int DefaultPopupCoreReadyTimeoutMs = 15000;
    private static TimeSpan PopupCoreReadyTimeout =>
        int.TryParse(Environment.GetEnvironmentVariable(PopupCoreReadyTimeoutEnvironmentVariable), out var timeoutMs)
            ? TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000, 60000))
            : TimeSpan.FromMilliseconds(DefaultPopupCoreReadyTimeoutMs);
    private static readonly Dictionary<string, Task<CoreWebView2Environment>> Environments = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, CoreWebView2Profile> Profiles = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim EnvironmentLifecycleGate = new(1, 1);
    private readonly Dictionary<string, BrowserTab> _tabs = new(StringComparer.Ordinal);
    private readonly ChatBrowserTabSelectionGate _selectionGate = new();
    private readonly CommandBar _toolbar = new()
    {
        DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
        IsDynamicOverflowEnabled = true,
        OverflowButtonVisibility = CommandBarOverflowButtonVisibility.Auto,
    };
    private readonly Grid _addressBar = new();
    private readonly TextBox _address = new() { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly AppBarButton _back = Command("Chat_Browser_Back", "Back", FluentIconCatalog.Back);
    private readonly AppBarButton _forward = Command("Chat_Browser_Forward", "Forward", FluentIconCatalog.ChevronR);
    private readonly AppBarButton _reload = Command("Chat_Browser_Reload", "Reload", FluentIconCatalog.Refresh);
    private readonly AppBarButton _external = Command(
        "Chat_Browser_OpenExternal", "Open in default browser", FluentIconCatalog.OpenInBrowser);
    private readonly AppBarButton _copy = Command("Chat_Browser_CopyLink", "Copy link", FluentIconCatalog.Copy);
    private readonly Button _go = Button("Chat_Browser_Go", "Go");
    private readonly TabView _tabView = new() { IsAddTabButtonVisible = false };
    private readonly InfoBar _notice = new() { IsOpen = false, IsClosable = true, Severity = InfoBarSeverity.Warning };
    private string? _selectedId;
    private string? _profileId;
    private IReadOnlyList<ChatBrowserTab> _models = [];
    private Action<string>? _selectTab;
    private Action<string>? _closeTab;
    private Func<Uri, bool>? _openTab;
    private Func<Uri, ChatBrowserPopupOpenResult>? _openPopupTab;
    private Action<string, Uri, string?>? _pageChanged;
    private Action<string>? _popupAssignmentCompleted;
    private (string Text, string TargetUri)? _pendingAddressSubmission;
    private Uri? _activeUri;
    private bool _profileVerified;
    private static App? CurrentApp => Application.Current as App;

    public ChatBrowserWebHost()
    {
        IsTabStop = false;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _toolbar.PrimaryCommands.Add(_back);
        _toolbar.PrimaryCommands.Add(_forward);
        _toolbar.PrimaryCommands.Add(_reload);
        _toolbar.SecondaryCommands.Add(_external);
        _toolbar.SecondaryCommands.Add(_copy);
        _toolbar.Margin = new Thickness(8, 4, 8, 0);
        _addressBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _addressBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _addressBar.Margin = new Thickness(8, 0, 8, 8);
        Grid.SetColumn(_go, 1);
        _addressBar.Children.Add(_address);
        _addressBar.Children.Add(_go);
        _address.KeyDown += OnAddressKeyDown;
        _back.Click += (_, _) => ActiveCore()?.GoBack();
        _forward.Click += (_, _) => ActiveCore()?.GoForward();
        _reload.Click += (_, _) => ActiveCore()?.Reload();
        _go.Click += (_, _) => NavigateAddress();
        _external.Click += async (_, _) => await OpenExternalAsync(_activeUri);
        _copy.Click += (_, _) => CopyAddress();
        _tabView.SelectionChanged += OnSelectionChanged;
        _tabView.TabCloseRequested += OnTabCloseRequested;
        _notice.Closed += (_, _) => _notice.ActionButton = null;
        root.Children.Add(_toolbar);
        Grid.SetRow(_addressBar, 1);
        root.Children.Add(_addressBar);
        Grid.SetRow(_tabView, 2);
        root.Children.Add(_tabView);
        Grid.SetRow(_notice, 3);
        root.Children.Add(_notice);
        Content = root;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    internal void Update(
        IReadOnlyList<ChatBrowserTab> tabs,
        string? selectedId,
        string? profileId,
        bool profileVerified,
        Action<string> selectTab,
        Action<string> closeTab,
        Func<Uri, bool> openTab,
        Func<Uri, ChatBrowserPopupOpenResult> openPopupTab,
        Action<string, Uri, string?> pageChanged,
        Action<string>? popupAssignmentCompleted = null)
    {
        _selectionGate.DuringReconciliation(() =>
            UpdateCore(tabs, selectedId, profileId, profileVerified, selectTab, closeTab, openTab, openPopupTab,
                pageChanged, popupAssignmentCompleted));
    }

    private void UpdateCore(
        IReadOnlyList<ChatBrowserTab> tabs,
        string? selectedId,
        string? profileId,
        bool profileVerified,
        Action<string> selectTab,
        Action<string> closeTab,
        Func<Uri, bool> openTab,
        Func<Uri, ChatBrowserPopupOpenResult> openPopupTab,
        Action<string, Uri, string?> pageChanged,
        Action<string>? popupAssignmentCompleted)
    {
        _selectTab = selectTab;
        _closeTab = closeTab;
        _openTab = openTab;
        _openPopupTab = openPopupTab;
        _pageChanged = pageChanged;
        if (popupAssignmentCompleted is not null)
            _popupAssignmentCompleted = popupAssignmentCompleted;
        _profileVerified = profileVerified;
        if (!string.Equals(_profileId, profileId, StringComparison.Ordinal))
        {
            _pendingAddressSubmission = null;
            CloseTabs();
            _profileId = profileId;
        }

        var current = tabs.ToDictionary(tab => tab.Id, StringComparer.Ordinal);
        foreach (var stale in _tabs.Keys.Where(id => !current.ContainsKey(id)).ToArray())
            RemoveTab(stale);
        foreach (var model in tabs)
            EnsureTab(model);

        _models = tabs;
        _selectedId = selectedId;
        _tabView.IsEnabled = profileVerified;
        _toolbar.IsEnabled = profileVerified;
        _addressBar.IsHitTestVisible = profileVerified;
        _address.IsEnabled = profileVerified;
        _go.IsEnabled = profileVerified;
        foreach (var tab in _tabs.Values)
            tab.View.IsHitTestVisible = profileVerified;
        var selected = _tabs.GetValueOrDefault(selectedId ?? string.Empty);
        if (selected is not null && !ReferenceEquals(_tabView.SelectedItem, selected.Item))
            _tabView.SelectedItem = selected.Item;
        UpdateActiveControls(selected);
    }

    private BrowserTab EnsureTab(ChatBrowserTab model)
    {
        if (!_tabs.TryGetValue(model.Id, out var tab))
        {
            tab = CreateTab(model);
            _tabs.Add(model.Id, tab);
            _tabView.TabItems.Add(tab.Item);
        }

        tab.Model = model;
        if (tab.AwaitingWindowAssignment && !model.OpenedByPopup)
            tab.AwaitingWindowAssignment = false;
        tab.Item.Header = DisplayTitle(model);
        if (!tab.AwaitingWindowAssignment && ChatBrowserNavigationPolicy.IsAllowed(model.Uri))
        {
            var requested = model.Uri.AbsoluteUri;
            if (!string.Equals(tab.RequestedUri, requested, StringComparison.Ordinal))
            {
                tab.RequestedUri = requested;
                if (tab.View.CoreWebView2 is { } core)
                    Navigate(core, model.Uri);
            }
        }
        StartInitializationIfReady(tab);
        return tab;
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        Update(_models, _selectedId, _profileId, _profileVerified,
            _selectTab ?? (_ => { }), _closeTab ?? (_ => { }), _openTab ?? (_ => false),
            _openPopupTab ?? (_ => new ChatBrowserPopupOpenResult(null, false)),
            _pageChanged ?? ((_, _, _) => { }), _popupAssignmentCompleted);
    }

    private static Button Button(string key, string fallback)
    {
        var button = new Button { Content = ChatMarkdownPresentation.Localized(key, fallback), MinWidth = 0 };
        AutomationProperties.SetName(button, ChatMarkdownPresentation.Localized(key, fallback));
        return button;
    }

    private static AppBarButton Command(string key, string fallback, string glyph)
    {
        var label = ChatMarkdownPresentation.Localized(key, fallback);
        var button = new AppBarButton
        {
            Label = label,
            Icon = FluentIconCatalog.Build(glyph),
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private BrowserTab CreateTab(ChatBrowserTab model)
    {
        var view = new WebView2 { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        var item = new TabViewItem
        {
            Header = DisplayTitle(model),
            Content = view,
            IsClosable = true,
            Tag = model.Id,
        };
        return new BrowserTab
        {
            Model = model,
            View = view,
            Item = item,
            NewWindowCoreReady = model.OpenedByPopup
                ? new TaskCompletionSource<CoreWebView2>(TaskCreationOptions.RunContinuationsAsynchronously)
                : null,
            AwaitingWindowAssignment = model.OpenedByPopup,
        };
    }

    private void StartInitializationIfReady(BrowserTab tab)
    {
        if (!ChatBrowserNavigationPolicy.ShouldInitializeTab(
                IsLoaded, _profileVerified, _profileId, tab.IsClosed, tab.InitializationStarted))
            return;
        tab.InitializationStarted = true;
        _ = InitializeTabAsync(tab, _profileId);
    }

    private async Task InitializeTabAsync(BrowserTab tab, string? profileId)
    {
        if (!ChatBrowserNavigationPolicy.IsAllowed(tab.Model.Uri) || profileId is null)
            return;
        try
        {
            var environment = await GetEnvironmentAsync(profileId).ConfigureAwait(true);
            await tab.View.EnsureCoreWebView2Async(environment);
            if (tab.IsClosed || tab.Initialization.IsCancellationRequested || !_tabs.ContainsKey(tab.Model.Id))
            {
                tab.View.Close();
                return;
            }
            Configure(tab);
            var core = tab.View.CoreWebView2;
            tab.NewWindowCoreReady?.TrySetResult(core);
            if (!tab.AwaitingWindowAssignment)
                Navigate(core, InitialNavigationUri(tab));
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or COMException)
        {
            tab.NewWindowCoreReady?.TrySetException(ex);
            if (!tab.IsClosed)
            {
                tab.InitializationStarted = false;
                Logger.Warn($"[ChatBrowser] WebView2 initialization failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
                ShowNotice("Chat_Browser_InitFailed", "The in-app browser could not start.", tab.Model.Uri);
            }
        }
    }

    private static async Task<CoreWebView2Environment> GetEnvironmentAsync(string profileId)
    {
        if (!ChatBrowserProfileIdentity.TryParse(profileId, out var identity))
            throw new InvalidOperationException("The active Gateway does not have a valid browser profile identity.");
        Task<CoreWebView2Environment> environment;
        await EnvironmentLifecycleGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var root = Path.Combine(AppIdentity.ResolveLocalDataDirectory(), "WebView2-Chat");
            await PruneObsoleteProfilesAsync(root, identity).ConfigureAwait(true);
            lock (Environments)
            {
                var key = identity.EnvironmentKey;
                if (Environments.TryGetValue(key, out var existing) && !existing.IsFaulted && !existing.IsCanceled)
                {
                    environment = existing;
                }
                else
                {
                    var userData = Path.Combine(root, identity.GatewayKey, identity.PrincipalKey);
                    Directory.CreateDirectory(userData);
                    environment = CoreWebView2Environment.CreateWithOptionsAsync(
                        null, userData, new CoreWebView2EnvironmentOptions()).AsTask();
                    Environments[key] = environment;
                }
            }
        }
        finally
        {
            EnvironmentLifecycleGate.Release();
        }
        return await environment.ConfigureAwait(true);
    }

    private static async Task PruneObsoleteProfilesAsync(string root, ChatBrowserProfileIdentity current)
    {
        var records = CurrentApp?.Registry?.GetAll();
        if (records is null)
            return;

        var registeredGateways = records
            .Select(record => ChatBrowserProfileIdentity.TryGetGatewayKey(record.Id, out var key) ? key : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        await ChatBrowserProfileDirectoryPruner.PruneAsync(
            root, current, registeredGateways, CleanupProfileDirectoryAsync, Logger.Warn).ConfigureAwait(true);
    }

    private static async Task<bool> CleanupProfileDirectoryAsync(string path, string gatewayKey, string? principalKey)
    {
        var profileKey = principalKey is null ? null : $"{gatewayKey}:{principalKey}";
        var profilesToClear = new List<CoreWebView2Profile>();
        var preserveDirectory = false;
        if (profileKey is null)
        {
            var environmentPrefix = $"{gatewayKey}:";
            lock (Environments)
            {
                foreach (var activeProfileKey in Environments.Keys
                             .Where(key => key.StartsWith(environmentPrefix, StringComparison.Ordinal))
                             .ToArray())
                {
                    if (Profiles.TryGetValue(activeProfileKey, out var activeProfile))
                        profilesToClear.Add(activeProfile);
                    else if (Environments.TryGetValue(activeProfileKey, out var activeEnvironment) &&
                        !activeEnvironment.IsFaulted && !activeEnvironment.IsCanceled)
                        preserveDirectory = true;
                }
                preserveDirectory |= Profiles.Keys.Any(key =>
                    key.StartsWith(environmentPrefix, StringComparison.Ordinal));
            }
        }
        else
        {
            lock (Environments)
            {
                if (Profiles.TryGetValue(profileKey, out var profile))
                    profilesToClear.Add(profile);
                preserveDirectory = profilesToClear.Count > 0 ||
                    Environments.TryGetValue(profileKey, out var environment) &&
                    !environment.IsFaulted && !environment.IsCanceled;
            }
        }

        var cleanupCompleted = true;
        foreach (var profile in profilesToClear)
            cleanupCompleted &= await ClearBrowsingDataAsync(profile).ConfigureAwait(true);
        if (preserveDirectory)
            return cleanupCompleted;

        try
        {
            await Task.Run(() => DeleteProfileTree(path)).ConfigureAwait(true);
            return cleanupCompleted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"[ChatBrowser] Obsolete browser profile could not be removed: {ex.GetType().Name}");
            return false;
        }
    }

    private static async Task<bool> ClearBrowsingDataAsync(CoreWebView2Profile profile)
    {
        try
        {
            await profile.ClearBrowsingDataAsync();
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            Logger.Warn($"[ChatBrowser] Obsolete browser profile data could not be cleared: {ex.GetType().Name}");
            return false;
        }
    }

    private static void DeleteProfileTree(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) == 0)
                File.Delete(entry);
            else if ((attributes & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(entry);
            else
                DeleteProfileTree(entry);
        }
        Directory.Delete(path);
    }

    private void Configure(BrowserTab tab)
    {
        if (tab.View.CoreWebView2 is not { } core)
            return;
        if (ChatBrowserProfileIdentity.TryParse(_profileId, out var profileIdentity))
        {
            lock (Environments)
                Profiles[profileIdentity.EnvironmentKey] = core.Profile;
        }
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsScriptEnabled = true;
        core.NavigationStarting += (_, args) =>
        {
            if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) || !ChatBrowserNavigationPolicy.IsAllowed(uri))
            {
                args.Cancel = true;
                if (tab.PendingNavigationId == args.NavigationId)
                {
                    tab.PendingNavigationId = null;
                    tab.PendingUri = null;
                    ClearAddressSubmission(tab);
                    if (IsSelected(tab))
                        UpdateActiveControls(tab);
                }
                return;
            }

            if (tab.AddressNavigationId is { } addressNavigationId &&
                addressNavigationId != args.NavigationId)
                ClearAddressSubmission(tab);
            if (tab.AddressSubmissionText is null &&
                _pendingAddressSubmission is { } submission &&
                IsSelected(tab) &&
                string.Equals(uri.AbsoluteUri, submission.TargetUri, StringComparison.Ordinal))
            {
                tab.AddressSubmissionText = submission.Text;
                tab.AddressSubmissionTargetUri = submission.TargetUri;
                _pendingAddressSubmission = null;
            }
            if (tab.AddressSubmissionText is not null &&
                (tab.AddressNavigationId == args.NavigationId ||
                 string.Equals(uri.AbsoluteUri, tab.AddressSubmissionTargetUri, StringComparison.Ordinal)))
                tab.AddressNavigationId = args.NavigationId;
            tab.PendingNavigationId = args.NavigationId;
            tab.PendingUri = uri;
            if (IsSelected(tab))
                UpdateActiveControls(tab);
        };
        core.SourceChanged += (_, _) =>
        {
            if (tab.View.Source is not { } uri || !ChatBrowserNavigationPolicy.IsAllowed(uri))
                return;
            if (tab.PendingNavigationId is not null)
            {
                tab.PendingUri = uri;
                if (IsSelected(tab))
                    UpdateActiveControls(tab);
                return;
            }
            if (!string.Equals(tab.Model.Uri.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal))
            {
                var submittedText = string.Equals(
                    uri.AbsoluteUri, tab.AddressSubmissionTargetUri, StringComparison.Ordinal)
                    ? tab.AddressSubmissionText
                    : null;
                tab.RequestedUri = uri.AbsoluteUri;
                tab.Model = tab.Model with { Uri = uri, Title = core.DocumentTitle };
                tab.Item.Header = DisplayTitle(tab.Model);
                if (submittedText is not null)
                    ClearAddressSubmission(tab);
                _pageChanged?.Invoke(tab.Model.Id, uri, core.DocumentTitle);
                if (submittedText is not null && IsSelected(tab) &&
                    string.Equals(_address.Text, submittedText, StringComparison.Ordinal))
                    _address.Text = uri.AbsoluteUri;
            }
            if (IsSelected(tab))
                UpdateActiveControls(tab);
        };
        core.NavigationCompleted += (_, args) =>
        {
            if (tab.PendingNavigationId != args.NavigationId)
                return;

            tab.PendingNavigationId = null;
            tab.PendingUri = null;
            var submittedText = tab.AddressNavigationId == args.NavigationId
                ? tab.AddressSubmissionText
                : null;
            if (tab.AddressNavigationId == args.NavigationId)
                ClearAddressSubmission(tab);

            if (args.IsSuccess && tab.View.Source is { } uri && ChatBrowserNavigationPolicy.IsAllowed(uri))
            {
                tab.RequestedUri = uri.AbsoluteUri;
                tab.Model = tab.Model with { Uri = uri, Title = core.DocumentTitle };
                tab.Item.Header = DisplayTitle(tab.Model);
                _pageChanged?.Invoke(tab.Model.Id, uri, core.DocumentTitle);
                if (submittedText is not null && IsSelected(tab) &&
                    string.Equals(_address.Text, submittedText, StringComparison.Ordinal))
                    _address.Text = uri.AbsoluteUri;
            }
            else
            {
                tab.RequestedUri = ChatBrowserNavigationPolicy.ResolveFailedNavigationAddress(
                    tab.View.Source, tab.RequestedUri, tab.Model.Uri).AbsoluteUri;
                tab.Item.Header = DisplayTitle(tab.Model);
            }

            if (IsSelected(tab))
                UpdateActiveControls(tab);
        };
        core.DocumentTitleChanged += (_, _) =>
        {
            if (tab.PendingNavigationId is not null)
                return;

            var uri = Uri.TryCreate(tab.RequestedUri, UriKind.Absolute, out var requestedUri) &&
                ChatBrowserNavigationPolicy.IsAllowed(requestedUri)
                    ? requestedUri
                    : tab.Model.Uri;
            tab.Model = tab.Model with { Title = core.DocumentTitle };
            tab.Item.Header = DisplayTitle(tab.Model);
            _pageChanged?.Invoke(tab.Model.Id, uri, core.DocumentTitle);
        };
        core.NewWindowRequested += (_sender, args) =>
        {
            var deferral = args.GetDeferral();
            args.Handled = true;
            _ = CompleteNewWindowRequestAsync(args, deferral.Complete);
        };
        core.DownloadStarting += (_, args) =>
        {
            args.Cancel = true;
            ShowNotice("Chat_Browser_DownloadBlocked",
                "Downloads are not available in the in-app browser. Open the page in your default browser to download it.",
                tab.View.Source ?? tab.Model.Uri);
        };
        core.PermissionRequested += (_, args) =>
        {
            args.State = CoreWebView2PermissionState.Deny;
            args.Handled = true;
        };
        core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        core.ProcessFailed += (_, _) => ShowNotice("Chat_Browser_ProcessFailed",
            "The in-app browser stopped responding. Open the page in your default browser.", tab.View.Source ?? tab.Model.Uri);
    }

    private static void Navigate(CoreWebView2 core, Uri uri)
    {
        if (ChatBrowserNavigationPolicy.IsAllowed(uri))
            core.Navigate(uri.AbsoluteUri);
    }

    private static Uri InitialNavigationUri(BrowserTab tab) =>
        Uri.TryCreate(tab.AddressSubmissionTargetUri, UriKind.Absolute, out var submittedUri) &&
        ChatBrowserNavigationPolicy.IsAllowed(submittedUri)
            ? submittedUri
            : tab.Model.Uri;

    private CoreWebView2? ActiveCore() =>
        _tabs.GetValueOrDefault(_selectedId ?? string.Empty)?.View.CoreWebView2;

    private bool IsSelected(BrowserTab tab) =>
        string.Equals(tab.Model.Id, _selectedId, StringComparison.Ordinal);

    private void UpdateActiveControls(BrowserTab? selected)
    {
        var canInteract = _profileVerified && selected?.AwaitingWindowAssignment != true;
        _activeUri = selected is null
            ? null
            : ChatBrowserNavigationPolicy.ActiveAddressUri(
                selected.PendingUri, selected.RequestedUri, selected.Model.Uri);
        UpdateAddressTextIfUnfocused(_activeUri);
        var core = selected?.View.CoreWebView2;
        _toolbar.IsEnabled = canInteract;
        _addressBar.IsHitTestVisible = canInteract;
        _address.IsEnabled = canInteract;
        _go.IsEnabled = canInteract;
        _back.IsEnabled = canInteract && core?.CanGoBack == true;
        _forward.IsEnabled = canInteract && core?.CanGoForward == true;
        _reload.IsEnabled = canInteract && core is not null;
        _external.IsEnabled = canInteract && _activeUri is not null;
        _copy.IsEnabled = canInteract && _activeUri is not null;
    }

    private void UpdateAddressTextIfUnfocused(Uri? uri)
    {
        if (_address.FocusState != FocusState.Unfocused)
            return;

        var text = uri?.AbsoluteUri ?? string.Empty;
        if (!string.Equals(_address.Text, text, StringComparison.Ordinal))
            _address.Text = text;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_tabView.SelectedItem is TabViewItem { Tag: string id })
        {
            _selectionGate.ForwardUserSelection(id, selectedId =>
            {
                _selectedId = selectedId;
                _selectTab?.Invoke(selectedId);
                UpdateActiveControls(_tabs.GetValueOrDefault(selectedId));
            });
        }
    }

    private async Task CompleteNewWindowRequestAsync(
        CoreWebView2NewWindowRequestedEventArgs args,
        Action completeDeferral)
    {
        BrowserTab? popupTab = null;
        Uri? popupUri = null;
        try
        {
            if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                !ChatBrowserNavigationPolicy.IsAllowedPopup(args.IsUserInitiated, uri))
                return;
            popupUri = uri;

            var result = _openPopupTab?.Invoke(uri) ?? new ChatBrowserPopupOpenResult(null, false);
            if (result.Tab is not { } model)
            {
                if (ChatBrowserNavigationPolicy.ShouldShowPopupTabLimitNotice(
                        args.IsUserInitiated, uri, panelAccepted: false, tabLimitReached: result.TabLimitReached))
                    ShowNotice(
                        "Chat_Browser_TabLimitReached",
                        "The in-app browser supports up to 10 tabs. Open this page in your default browser.",
                        uri);
                return;
            }

            popupTab = EnsureTab(model);
            _selectedId = popupTab.Model.Id;
            _selectionGate.DuringReconciliation(() => _tabView.SelectedItem = popupTab.Item);
            UpdateActiveControls(popupTab);

            if (popupTab.NewWindowCoreReady is not { } coreReady)
                throw new InvalidOperationException("The popup tab did not create an uninitialized WebView.");
            var newWindowCore = await coreReady.Task
                .WaitAsync(PopupCoreReadyTimeout, popupTab.Initialization.Token)
                .ConfigureAwait(true);
            if (popupTab.IsClosed ||
                !popupTab.AwaitingWindowAssignment ||
                !_tabs.TryGetValue(popupTab.Model.Id, out var currentTab) ||
                !ReferenceEquals(currentTab, popupTab))
                return;

            popupTab.RequestedUri = uri.AbsoluteUri;
            popupTab.AwaitingWindowAssignment = false;
            args.NewWindow = newWindowCore;
            _popupAssignmentCompleted?.Invoke(popupTab.Model.Id);
        }
        catch (OperationCanceledException) when (popupTab?.Initialization.IsCancellationRequested == true)
        {
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or
            IOException or COMException or TimeoutException)
        {
            if (popupTab is not null && !popupTab.IsClosed)
                _closeTab?.Invoke(popupTab.Model.Id);
            if (popupTab?.NewWindowCoreReady?.Task.IsFaulted != true)
            {
                Logger.Warn($"[ChatBrowser] Popup WebView initialization failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
                ShowNotice(
                    "Chat_Browser_InitFailed", "The in-app browser could not start.", popupTab?.Model.Uri ?? popupUri);
            }
        }
        finally
        {
            try
            {
                completeDeferral();
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException)
            {
                Logger.Warn($"[ChatBrowser] Popup request deferral could not be completed: {ex.GetType().Name}");
            }
        }
    }

    private void OnTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Tab.Tag is string id)
            _closeTab?.Invoke(id);
    }

    private void OnAddressKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            NavigateAddress();
        }
    }

    private void NavigateAddress()
    {
        if (!_profileVerified ||
            _tabs.GetValueOrDefault(_selectedId ?? string.Empty)?.AwaitingWindowAssignment == true)
            return;

        var submittedText = _address.Text;
        var value = submittedText.Trim();
        _pendingAddressSubmission = null;
        if (_tabs.GetValueOrDefault(_selectedId ?? string.Empty) is { } currentTab)
            ClearAddressSubmission(currentTab);

        if (!Uri.TryCreate(value.Contains("://", StringComparison.Ordinal) ? value : $"https://{value}",
                UriKind.Absolute, out var uri) || !ChatBrowserNavigationPolicy.IsAllowed(uri))
        {
            ShowNotice("Chat_Browser_InvalidAddress", "Enter an HTTP or HTTPS address.", null);
            return;
        }
        var tab = _tabs.GetValueOrDefault(_selectedId ?? string.Empty);
        if (tab is null)
        {
            _pendingAddressSubmission = (submittedText, uri.AbsoluteUri);
            if (_openTab?.Invoke(uri) != true)
                _pendingAddressSubmission = null;
            return;
        }
        tab.AddressSubmissionText = submittedText;
        tab.AddressSubmissionTargetUri = uri.AbsoluteUri;
        tab.AddressNavigationId = null;
        if (tab.View.CoreWebView2 is { } core)
            Navigate(core, uri);
    }

    private static void ClearAddressSubmission(BrowserTab tab)
    {
        tab.AddressSubmissionText = null;
        tab.AddressSubmissionTargetUri = null;
        tab.AddressNavigationId = null;
    }

    private async Task OpenExternalAsync(Uri? uri)
    {
        if (!ChatBrowserNavigationPolicy.IsAllowed(uri))
            return;
        try
        {
            if (await Launcher.LaunchUriAsync(uri))
                return;
            ShowNotice("Chat_Browser_ExternalFailed", "Windows could not open the link.", uri);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            Logger.Warn($"[ChatBrowser] External browser launch failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
            ShowNotice("Chat_Browser_ExternalFailed", "Windows could not open the link.", uri);
        }
    }

    private void CopyAddress()
    {
        if (_activeUri is { } uri && !ClipboardHelper.TryCopyText(uri.AbsoluteUri, flush: true))
            ShowNotice("Chat_Browser_CopyFailed", "The link could not be copied.", uri);
    }

    private void ShowNotice(string key, string fallback, Uri? uri)
    {
        _notice.Message = ChatMarkdownPresentation.Localized(key, fallback);
        _notice.ActionButton = uri is not null && ChatBrowserNavigationPolicy.IsAllowed(uri)
            ? Button("Chat_Browser_OpenExternal", "Open in default browser")
            : null;
        if (_notice.ActionButton is Button button)
        {
            button.Click += async (_, _) => await OpenExternalAsync(uri);
            _notice.ActionButton = button;
        }
        _notice.IsOpen = true;
    }

    private static string DisplayTitle(ChatBrowserTab tab) =>
        string.IsNullOrWhiteSpace(tab.Title) ? tab.Uri.Host : tab.Title;

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Update(_models, _selectedId, _profileId, _profileVerified,
            _selectTab ?? (_ => { }), _closeTab ?? (_ => { }), _openTab ?? (_ => false),
            _openPopupTab ?? (_ => new ChatBrowserPopupOpenResult(null, false)),
            _pageChanged ?? ((_, _, _) => { }), _popupAssignmentCompleted);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        void CloseIfStillUnloaded()
        {
            if (!ChatBrowserNavigationPolicy.ShouldCloseTabsAfterUnload(IsLoaded))
                return;

            foreach (var tab in _tabs.Values.ToArray())
                if (tab.Model.OpenedByPopup)
                    _popupAssignmentCompleted?.Invoke(tab.Model.Id);
            CloseTabs();
        }

        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (dispatcher is null || !dispatcher.TryEnqueue(CloseIfStillUnloaded))
            CloseIfStillUnloaded();
    }

    private void RemoveTab(string id)
    {
        if (!_tabs.Remove(id, out var tab))
            return;
        tab.IsClosed = true;
        tab.Initialization.Cancel();
        tab.NewWindowCoreReady?.TrySetCanceled(tab.Initialization.Token);
        _tabView.TabItems.Remove(tab.Item);
        tab.View.Close();
        tab.Initialization.Dispose();
    }

    private void CloseTabs() => _selectionGate.DuringReconciliation(() =>
    {
        foreach (var id in _tabs.Keys.ToArray())
            RemoveTab(id);
    });
}

[GenerateReactorWrapper(typeof(ChatBrowserWebHost), AutoDiscover = false, RegisterAssembly = false)]
internal sealed partial record ChatBrowserWebHostElement;
