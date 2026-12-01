using OpenClaw.TestSupport;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatBrowserWebHostContractTests
{
    [Fact]
    public void BrowserHost_DisablesPrivilegedBridgesAndBlocksUntrustedCapabilities()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));

        Assert.Contains("settings.AreHostObjectsAllowed = false;", source);
        Assert.Contains("settings.IsWebMessageEnabled = false;", source);
        Assert.Contains("settings.AreDevToolsEnabled = false;", source);
        Assert.Contains("core.PermissionRequested", source);
        Assert.Contains("args.State = CoreWebView2PermissionState.Deny;", source);
        Assert.Contains("core.DownloadStarting", source);
        Assert.Contains("args.Cancel = true;", source);
        Assert.Contains("core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;", source);
        Assert.Contains("core.NewWindowRequested", source);
        Assert.Contains("ChatBrowserNavigationPolicy.IsAllowed(uri)", source);
        Assert.Contains("ChatBrowserNavigationPolicy.IsAllowedPopup(args.IsUserInitiated, uri)", source);
    }

    [Fact]
    public void BrowserHost_InitializesPendingTabsOnLoadAndFencesSharedControlsToTheSelectedTab()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));

        Assert.Contains("StartInitializationIfReady(tab);", source);
        Assert.Contains("ChatBrowserNavigationPolicy.ShouldInitializeTab(", source);
        Assert.Contains("if (IsSelected(tab))", source);
        Assert.Contains("Update(_models, _selectedId, _profileId, _profileVerified,", source);
    }

    [Fact]
    public async Task BrowserProfiles_PrunesHashedDeletedGatewayAndObsoletePrincipalDirectories()
    {
        using var temp = new TempDirectory("chat-browser-profiles-");
        const string currentGatewayId = "0123456789abcdef";
        const string deletedGatewayId = "fedcba9876543210";
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey(currentGatewayId, out var currentGatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey(deletedGatewayId, out var deletedGatewayKey));
        Assert.StartsWith("h", currentGatewayKey);
        Assert.StartsWith("h", deletedGatewayKey);
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create(currentGatewayId, "current-principal"), out var current));

        var currentProfilePath = temp.Combine(currentGatewayKey, current.PrincipalKey);
        var obsoletePrincipalPath = temp.Combine(currentGatewayKey, new string('a', 64));
        var deletedGatewayPath = temp.Combine(deletedGatewayKey, new string('b', 64));
        Directory.CreateDirectory(currentProfilePath);
        Directory.CreateDirectory(obsoletePrincipalPath);
        Directory.CreateDirectory(deletedGatewayPath);

        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path,
            current,
            new HashSet<string>(StringComparer.Ordinal) { currentGatewayKey },
            (path, _, _) =>
            {
                Directory.Delete(path, recursive: true);
                return Task.FromResult(true);
            },
            _ => { }));

        Assert.True(Directory.Exists(currentProfilePath));
        Assert.False(Directory.Exists(obsoletePrincipalPath));
        Assert.False(Directory.Exists(deletedGatewayPath));
    }

    [Fact]
    public async Task BrowserProfiles_CachesCompletedPruneUntilRegistrySnapshotChanges()
    {
        using var temp = new TempDirectory("chat-browser-prune-cache-");
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey("0123456789abcdef", out var currentGatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey("fedcba9876543210", out var otherGatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create("0123456789abcdef", "current-principal"), out var current));
        Directory.CreateDirectory(temp.Combine(currentGatewayKey, current.PrincipalKey));
        Directory.CreateDirectory(temp.Combine(currentGatewayKey, new string('a', 64)));
        var registeredGateways = new HashSet<string>(StringComparer.Ordinal) { currentGatewayKey };
        var cleanupCalls = 0;
        Task<bool> Cleanup(string _path, string _gatewayKey, string? _principalKey)
        {
            cleanupCalls++;
            return Task.FromResult(true);
        }

        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, current, registeredGateways, Cleanup, _ => { }));
        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, current, registeredGateways, Cleanup, _ => { }));
        Assert.Equal(1, cleanupCalls);

        registeredGateways.Add(otherGatewayKey);
        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, current, registeredGateways, Cleanup, _ => { }));
        Assert.Equal(2, cleanupCalls);
    }

    [Fact]
    public async Task BrowserProfiles_ReprunesWhenSwitchingBackToAPreviouslyUsedPrincipal()
    {
        using var temp = new TempDirectory("chat-browser-prune-principal-switch-");
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey("0123456789abcdef", out var gatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create("0123456789abcdef", "principal-a"), out var principalA));
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create("0123456789abcdef", "principal-b"), out var principalB));
        Directory.CreateDirectory(temp.Combine(gatewayKey, principalA.PrincipalKey));
        var registeredGateways = new HashSet<string>(StringComparer.Ordinal) { gatewayKey };
        var cleanupCalls = 0;
        Task<bool> Cleanup(string path, string _, string? __)
        {
            cleanupCalls++;
            Directory.Delete(path, recursive: true);
            return Task.FromResult(true);
        }

        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, principalA, registeredGateways, Cleanup, _ => { }));

        var principalBPath = temp.Combine(gatewayKey, principalB.PrincipalKey);
        Directory.CreateDirectory(principalBPath);
        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, principalB, registeredGateways, Cleanup, _ => { }));
        Assert.False(Directory.Exists(temp.Combine(gatewayKey, principalA.PrincipalKey)));
        Assert.True(Directory.Exists(principalBPath));

        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, principalA, registeredGateways, Cleanup, _ => { }));

        Assert.Equal(2, cleanupCalls);
        Assert.False(Directory.Exists(principalBPath));
    }

    [Fact]
    public async Task BrowserProfiles_RetriesAnIncompletePrunePass()
    {
        using var temp = new TempDirectory("chat-browser-prune-retry-");
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey("0123456789abcdef", out var gatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create("0123456789abcdef", "current-principal"), out var current));
        Directory.CreateDirectory(temp.Combine(gatewayKey, current.PrincipalKey));
        Directory.CreateDirectory(temp.Combine(gatewayKey, new string('a', 64)));
        var cleanupCalls = 0;
        Task<bool> Cleanup(string _path, string _gatewayKey, string? _principalKey)
        {
            cleanupCalls++;
            return Task.FromResult(cleanupCalls > 1);
        }

        var gateways = new HashSet<string>(StringComparer.Ordinal) { gatewayKey };
        Assert.False(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, current, gateways, Cleanup, _ => { }));
        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path, current, gateways, Cleanup, _ => { }));
        Assert.Equal(2, cleanupCalls);
    }

    [Fact]
    public async Task BrowserProfiles_SkipsGatewayJunctionsAndPreservesTheirTargets()
    {
        using var temp = new TempDirectory("chat-browser-junction-");
        const string gatewayId = "0123456789abcdef";
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey(gatewayId, out var gatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create(gatewayId, "current-principal"), out var current));

        var root = temp.Combine("profiles");
        var externalGateway = temp.Combine("external-gateway");
        var externalPrincipal = Path.Combine(externalGateway, new string('a', 64));
        var gatewayJunction = Path.Combine(root, gatewayKey);
        Directory.CreateDirectory(externalPrincipal);
        Directory.CreateDirectory(root);
        CreateJunction(gatewayJunction, externalGateway);
        var cleanupCalls = 0;

        try
        {
            Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
                root,
                current,
                new HashSet<string>(StringComparer.Ordinal) { gatewayKey },
                (_, _, _) =>
                {
                    cleanupCalls++;
                    return Task.FromResult(true);
                },
                _ => { }));

            Assert.Equal(0, cleanupCalls);
            Assert.True(Directory.Exists(externalPrincipal));
        }
        finally
        {
            Directory.Delete(gatewayJunction);
        }
    }

    [Fact]
    public async Task BrowserProfiles_SkipsRootJunctionsAndPreservesTheirTargets()
    {
        using var temp = new TempDirectory("chat-browser-root-junction-");
        const string gatewayId = "0123456789abcdef";
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey(gatewayId, out var gatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create(gatewayId, "current-principal"), out var current));

        var externalRoot = temp.Combine("external-root");
        var externalProfile = Path.Combine(externalRoot, gatewayKey, current.PrincipalKey);
        var rootJunction = temp.Combine("profiles-link");
        Directory.CreateDirectory(externalProfile);
        CreateJunction(rootJunction, externalRoot);
        var cleanupCalls = 0;

        try
        {
            Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
                rootJunction,
                current,
                new HashSet<string>(StringComparer.Ordinal) { gatewayKey },
                (_, _, _) =>
                {
                    cleanupCalls++;
                    return Task.FromResult(true);
                },
                _ => { }));

            Assert.Equal(0, cleanupCalls);
            Assert.True(Directory.Exists(externalProfile));
        }
        finally
        {
            Directory.Delete(rootJunction);
        }
    }

    [Fact]
    public async Task BrowserProfiles_DoesNotPruneWhenTheCurrentGatewayIsUnregistered()
    {
        using var temp = new TempDirectory("chat-browser-unregistered-");
        const string gatewayId = "0123456789abcdef";
        Assert.True(ChatBrowserProfileIdentity.TryGetGatewayKey(gatewayId, out var gatewayKey));
        Assert.True(ChatBrowserProfileIdentity.TryParse(
            ChatBrowserProfileIdentity.Create(gatewayId, "current-principal"), out var current));

        var profile = temp.Combine(gatewayKey, current.PrincipalKey);
        Directory.CreateDirectory(profile);
        var cleanupCalls = 0;

        Assert.True(await ChatBrowserProfileDirectoryPruner.PruneAsync(
            temp.Path,
            current,
            new HashSet<string>(StringComparer.Ordinal),
            (_, _, _) =>
            {
                cleanupCalls++;
                return Task.FromResult(true);
            },
            _ => { }));

        Assert.Equal(0, cleanupCalls);
        Assert.True(Directory.Exists(profile));
    }

    [Fact]
    public void BrowserInitialization_WaitsForLoadedVerifiedAndLiveTab()
    {
        Assert.True(ChatBrowserNavigationPolicy.ShouldInitializeTab(
            isLoaded: true, profileVerified: true, profileId: "profile", isClosed: false, initializationStarted: false));
        Assert.False(ChatBrowserNavigationPolicy.ShouldInitializeTab(
            isLoaded: false, profileVerified: true, profileId: "profile", isClosed: false, initializationStarted: false));
        Assert.False(ChatBrowserNavigationPolicy.ShouldInitializeTab(
            isLoaded: true, profileVerified: false, profileId: "profile", isClosed: false, initializationStarted: false));
        Assert.False(ChatBrowserNavigationPolicy.ShouldInitializeTab(
            isLoaded: true, profileVerified: true, profileId: null, isClosed: false, initializationStarted: false));
        Assert.False(ChatBrowserNavigationPolicy.ShouldInitializeTab(
            isLoaded: true, profileVerified: true, profileId: "profile", isClosed: true, initializationStarted: false));
        Assert.False(ChatBrowserNavigationPolicy.ShouldInitializeTab(
            isLoaded: true, profileVerified: true, profileId: "profile", isClosed: false, initializationStarted: true));
    }

    [Fact]
    public void BrowserPopup_ShowsTabLimitFallbackOnlyForUnacceptedAllowedUserPopup()
    {
        var uri = new Uri("https://example.com/popup");

        Assert.True(ChatBrowserNavigationPolicy.ShouldShowPopupTabLimitNotice(
            isUserInitiated: true, uri, panelAccepted: false, tabLimitReached: true));
        Assert.False(ChatBrowserNavigationPolicy.ShouldShowPopupTabLimitNotice(
            isUserInitiated: true, uri, panelAccepted: true, tabLimitReached: true));
        Assert.False(ChatBrowserNavigationPolicy.ShouldShowPopupTabLimitNotice(
            isUserInitiated: true, uri, panelAccepted: false, tabLimitReached: false));
        Assert.False(ChatBrowserNavigationPolicy.ShouldShowPopupTabLimitNotice(
            isUserInitiated: false, uri, panelAccepted: false, tabLimitReached: true));
        Assert.False(ChatBrowserNavigationPolicy.ShouldShowPopupTabLimitNotice(
            isUserInitiated: true, new Uri("file:///C:/private.txt"), panelAccepted: false, tabLimitReached: true));
    }

    [Fact]
    public void BrowserSelectionGate_SuppressesProgrammaticChangesButForwardsUserSelections()
    {
        var gate = new ChatBrowserTabSelectionGate();
        var selectedId = "selected";
        var callbacks = 0;

        gate.DuringReconciliation(() =>
        {
            Assert.False(gate.ForwardUserSelection("neighbor", id =>
            {
                selectedId = id;
                callbacks++;
            }));
        });

        Assert.Equal("selected", selectedId);
        Assert.Equal(0, callbacks);
        Assert.True(gate.ForwardUserSelection("user-selected", id =>
        {
            selectedId = id;
            callbacks++;
        }));
        Assert.Equal("user-selected", selectedId);
        Assert.Equal(1, callbacks);
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(targetPath);
        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start cmd.exe to create a test junction.");
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void BrowserHost_DisablesInteractionsUntilTheProfileIsVerified()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));
        var panelHost = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorConversationPanelHost.cs"));

        Assert.Contains("_tabView.IsEnabled = profileVerified;", source, StringComparison.Ordinal);
        Assert.Contains("_toolbar.IsEnabled = profileVerified;", source, StringComparison.Ordinal);
        Assert.Contains("_addressBar.IsHitTestVisible = profileVerified;", source, StringComparison.Ordinal);
        Assert.Contains("_address.IsEnabled = profileVerified;", source, StringComparison.Ordinal);
        Assert.Contains("_go.IsEnabled = profileVerified;", source, StringComparison.Ordinal);
        Assert.Contains("tab.View.IsHitTestVisible = profileVerified;", source, StringComparison.Ordinal);
        Assert.Contains("ChatBrowserNavigationPolicy.ShouldInitializeTab(", source, StringComparison.Ordinal);
        Assert.Contains("state.BrowserProfileVerified,", panelHost, StringComparison.Ordinal);
        Assert.Contains("_selectionGate.DuringReconciliation", source, StringComparison.Ordinal);
        Assert.Contains("_selectionGate.ForwardUserSelection", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_PreservesPopupOpenerAndShowsFallbackAtTabLimit()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));

        Assert.Contains("args.GetDeferral()", source, StringComparison.Ordinal);
        Assert.Contains("args.NewWindow = newWindowCore;", source, StringComparison.Ordinal);
        Assert.Contains(".WaitAsync(PopupCoreReadyTimeout", source, StringComparison.Ordinal);
        Assert.Contains("Chat_Browser_TabLimitReached", source, StringComparison.Ordinal);
        Assert.Contains("ChatBrowserNavigationPolicy.ShouldShowPopupTabLimitNotice(", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DeferredBrowserLinksFallBackExternallyWhenInvalidated()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var linkActions = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatMarkdownLinkActions.cs"));

        Assert.Contains("TakeDiscardedBrowserOpen()", source, StringComparison.Ordinal);
        Assert.Contains("ChatMarkdownLinkActionCallbacks.OpenInlineOrFallback(", source, StringComparison.Ordinal);
        Assert.Contains("internal static async Task OpenDeferredExternallyAsync(Uri target)", linkActions, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_PreservesFocusedAddressInputDuringReconciliation()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));

        Assert.Contains("UpdateAddressTextIfUnfocused(_activeUri);", source, StringComparison.Ordinal);
        Assert.Contains("if (_address.FocusState != FocusState.Unfocused)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_address.Text = _activeUri?.AbsoluteUri", source, StringComparison.Ordinal);
        Assert.Contains("if (submittedText is not null && IsSelected(tab) &&", source, StringComparison.Ordinal);
        Assert.Contains("string.Equals(_address.Text, submittedText, StringComparison.Ordinal)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_CommitsFullNavigationOnSuccessAndSameDocumentChangesWhenIdle()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));
        var starting = source.IndexOf("core.NavigationStarting +=", StringComparison.Ordinal);
        var sourceChanged = source.IndexOf("core.SourceChanged +=", starting, StringComparison.Ordinal);
        var completed = source.IndexOf("core.NavigationCompleted +=", sourceChanged, StringComparison.Ordinal);
        var titleChanged = source.IndexOf("core.DocumentTitleChanged +=", completed, StringComparison.Ordinal);
        Assert.True(starting >= 0 && sourceChanged > starting && completed > sourceChanged && titleChanged > completed);

        var navigationStarting = source[starting..sourceChanged];
        Assert.DoesNotContain("_pageChanged", navigationStarting, StringComparison.Ordinal);
        Assert.Contains("tab.PendingUri = uri;", navigationStarting, StringComparison.Ordinal);
        Assert.Contains("UpdateActiveControls(tab);", navigationStarting, StringComparison.Ordinal);
        var sourceChangedHandler = source[sourceChanged..completed];
        Assert.Contains("tab.PendingNavigationId is not null", sourceChangedHandler, StringComparison.Ordinal);
        Assert.Contains("tab.PendingUri = uri;", sourceChangedHandler, StringComparison.Ordinal);
        Assert.Contains("tab.Model = tab.Model with { Uri = uri", sourceChangedHandler, StringComparison.Ordinal);
        Assert.Contains(
            "_pageChanged?.Invoke(tab.Model.Id, uri, core.DocumentTitle)",
            sourceChangedHandler, StringComparison.Ordinal);
        var navigationCompletedHandler = source[completed..titleChanged];
        Assert.Contains("if (args.IsSuccess && tab.View.Source is { } uri", navigationCompletedHandler, StringComparison.Ordinal);
        Assert.Contains("tab.RequestedUri = uri.AbsoluteUri;", source[completed..titleChanged], StringComparison.Ordinal);
        var failureBranchStart = navigationCompletedHandler.IndexOf("else", StringComparison.Ordinal);
        Assert.True(failureBranchStart >= 0);
        var failureBranch = navigationCompletedHandler[failureBranchStart..];
        Assert.Contains("ResolveFailedNavigationAddress", failureBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_DefersUnloadCleanupUntilReparentingHasSettled()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));
        var start = source.IndexOf("private void OnUnloaded", StringComparison.Ordinal);
        var end = source.IndexOf("private void RemoveTab", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var handler = source[start..end];

        Assert.Contains("DispatcherQueue.GetForCurrentThread()", handler, StringComparison.Ordinal);
        Assert.Contains("TryEnqueue(CloseIfStillUnloaded)", handler, StringComparison.Ordinal);
        Assert.Contains("ShouldCloseTabsAfterUnload(IsLoaded)", handler, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_AllowsInitializationToRetryAfterARecoverableFailure()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));
        var start = source.IndexOf("private async Task InitializeTabAsync", StringComparison.Ordinal);
        var end = source.IndexOf("private static async Task<CoreWebView2Environment>", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);

        Assert.Contains("tab.InitializationStarted = false;", source[start..end], StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_ReplaysAddressSubmittedBeforeCoreInitialization()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));

        Assert.Contains("if (!tab.AwaitingWindowAssignment)", source, StringComparison.Ordinal);
        Assert.Contains("Navigate(core, InitialNavigationUri(tab));", source, StringComparison.Ordinal);
        Assert.Contains("private static Uri InitialNavigationUri(BrowserTab tab)", source, StringComparison.Ordinal);
        Assert.Contains("Uri.TryCreate(tab.AddressSubmissionTargetUri, UriKind.Absolute", source, StringComparison.Ordinal);
        Assert.Contains("if (tab.View.CoreWebView2 is { } core)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_PopupAssignmentIsTransientAndControlsWaitForWebViewHandoff()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(
            root, "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));
        var panelState = File.ReadAllText(Path.Combine(
            root, "src", "OpenClaw.Tray.WinUI", "Chat", "ChatConversationPanelState.cs"));
        var panelHost = File.ReadAllText(Path.Combine(
            root, "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorConversationPanelHost.cs"));
        var popupCompletion = source.IndexOf(
            "_popupAssignmentCompleted?.Invoke(popupTab.Model.Id);", StringComparison.Ordinal);
        var windowAssignment = source.IndexOf("args.NewWindow = newWindowCore;", StringComparison.Ordinal);
        var readyAwait = source.IndexOf("var newWindowCore = await coreReady.Task", StringComparison.Ordinal);
        var assignmentGuard = source.IndexOf("!popupTab.AwaitingWindowAssignment", StringComparison.Ordinal);
        Assert.True(windowAssignment >= 0 && popupCompletion > windowAssignment);
        Assert.True(readyAwait >= 0 && assignmentGuard > readyAwait && windowAssignment > assignmentGuard);

        Assert.Contains("if (tab.Model.OpenedByPopup)", source, StringComparison.Ordinal);
        Assert.Contains("if (tab.AwaitingWindowAssignment && !model.OpenedByPopup)", source, StringComparison.Ordinal);
        Assert.Contains("if (popupAssignmentCompleted is not null)", source, StringComparison.Ordinal);
        Assert.Contains("_popupAssignmentCompleted = popupAssignmentCompleted;", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split(
            "_pageChanged ?? ((_, _, _) => { }), _popupAssignmentCompleted);",
            StringSplitOptions.None).Length - 1);
        Assert.Contains("id => state.CompleteBrowserPopupAssignment(id)", panelHost, StringComparison.Ordinal);
        Assert.Contains("with { OpenedByPopup = false }", panelState, StringComparison.Ordinal);
        Assert.Contains("var canInteract = _profileVerified && selected?.AwaitingWindowAssignment != true;", source,
            StringComparison.Ordinal);
        Assert.Contains("if (!_profileVerified ||", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHost_RefreshesSubmittedAddressAfterCommitWithoutClobberingNewInput()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));

        Assert.Contains("tab.AddressNavigationId == args.NavigationId", source, StringComparison.Ordinal);
        Assert.Contains("string.Equals(_address.Text, submittedText, StringComparison.Ordinal)", source, StringComparison.Ordinal);
        Assert.Contains("_address.Text = uri.AbsoluteUri;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserToolbar_UsesNativeDynamicOverflowAndSeparatesTheAddressRow()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));

        Assert.Contains("IsDynamicOverflowEnabled = true", source, StringComparison.Ordinal);
        Assert.Contains("OverflowButtonVisibility = CommandBarOverflowButtonVisibility.Auto", source, StringComparison.Ordinal);
        Assert.Contains("_toolbar.PrimaryCommands.Add(_back)", source, StringComparison.Ordinal);
        Assert.Contains("_toolbar.SecondaryCommands.Add(_external)", source, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(_addressBar, 1)", source, StringComparison.Ordinal);
        Assert.Contains("MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch", source, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkReaderCompletionUsesRequestAndConnectionIdentityInsteadOfPanelRevision()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var start = source.IndexOf("async Task LoadLinkReaderAsync", StringComparison.Ordinal);
        var end = source.IndexOf("bool OpenInlineChatLink", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var completion = source[start..end];

        Assert.Contains("cancellation.IsCancellationRequested", completion, StringComparison.Ordinal);
        Assert.Contains("bridge.LinkReaderConnectionEpoch == connectionEpoch", completion, StringComparison.Ordinal);
        Assert.Contains("LinkReaderSourceCurrent(bridge, connectionEpoch)", completion, StringComparison.Ordinal);
        Assert.Contains("clearCachedDocument = ChatLinkReaderPolicy.IsAuthorizationFailure(ex)", completion, StringComparison.Ordinal);
        Assert.Contains("_panels.UpdateLinkReaderTab(", completion, StringComparison.Ordinal);
        Assert.DoesNotContain("panelRevision", completion, StringComparison.Ordinal);
        Assert.Contains("_panels.CompleteLinkReaderRequest(tabId, cancellation)", completion, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkReaderCompletionDoesNotDependOnUnrelatedTimelineOrHistoryChanges()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var start = source.IndexOf("bool LinkReaderSourceCurrent", StringComparison.Ordinal);
        var end = source.IndexOf("bool CanLoadLinkPreview", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var predicate = source[start..end];

        Assert.Contains("selectedIdRef.Current != panelSession", predicate, StringComparison.Ordinal);
        Assert.Contains("currentProfile.IsAvailable", predicate, StringComparison.Ordinal);
        Assert.Contains("browserProfileId", predicate, StringComparison.Ordinal);
        Assert.Contains("currentThread.AgentId", predicate, StringComparison.Ordinal);
        Assert.DoesNotContain("TimelineGenerations", predicate, StringComparison.Ordinal);
        Assert.DoesNotContain("CurrentHistoryThreads", predicate, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkReaderGatewayBridgeRejectsMethodsOutsideTheAdvertisedReaderCatalog()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "IChatGatewayBridge.cs"));
        var start = source.IndexOf("RequestLinkReaderAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("EnsureLinkReaderReadAccess", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);

        Assert.Contains("ChatLinkReaderPolicy.IsReaderMethod(method, AdvertisedControlUiLinkReaders)", source[start..end], StringComparison.Ordinal);
        Assert.Contains("_client.AdvertisedServerMethods.Contains(method", source[start..end], StringComparison.Ordinal);
    }

    [Fact]
    public void LinkReaderCompletionAndPanelReconcileAgainstTheCurrentCapabilityCatalog()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));

        Assert.Contains("HasHandshakeSnapshot: true", source, StringComparison.Ordinal);
        Assert.Contains("readerCatalogConnectionEpochBeforeRead", source, StringComparison.Ordinal);
        Assert.Contains("IsReaderCatalogSnapshotAuthoritative(", source, StringComparison.Ordinal);
        Assert.Contains("_panels.ReconcileLinkReaders(advertisedLinkReaders, readerCatalogIsAuthoritative)", source, StringComparison.Ordinal);
        Assert.Contains("ReaderCatalog: readerCatalogKey", source, StringComparison.Ordinal);
        var start = source.IndexOf("async Task LoadLinkReaderAsync", StringComparison.Ordinal);
        var end = source.IndexOf("bool OpenInlineChatLink", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var completion = source[start..end];
        Assert.Contains("FindCurrentReaderDescriptor(", completion, StringComparison.Ordinal);
        Assert.Contains("bridge.AdvertisedControlUiLinkReaders", completion, StringComparison.Ordinal);
    }

    [Fact]
    public void HoverPreviewCompletionFencesAgainstItsCapturedReaderRoute()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var start = source.IndexOf("async Task<ChatMarkdownPreviewResult?> LoadLinkPreviewAsync", StringComparison.Ordinal);
        var end = source.IndexOf("var linkPreviewSource =", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var loader = source[start..end];

        Assert.Contains("TryResolveReaderClaim(", loader, StringComparison.Ordinal);
        Assert.Contains("IsPreviewRouteCurrent(", loader, StringComparison.Ordinal);
        var actions = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatMarkdownLinkActions.cs"));
        Assert.Contains("previewResult.IsCurrent()", actions, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedReaderRefreshKeepsCachedMarkdownAndShowsTheFailure()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatLinkReaderPanel.cs"));

        Assert.Contains("if (!string.IsNullOrWhiteSpace(tab.ReaderError))", source, StringComparison.Ordinal);
        Assert.Contains("children.Add(ReactorChatTimeline.RenderSafeMarkdown(document.Body", source, StringComparison.Ordinal);
        Assert.Contains("if (document.Stale)", source, StringComparison.Ordinal);
        Assert.Contains("Props.LinkActions.RetryLinkReader(tab.Id)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ReaderSlotsShareThePanelStripWithoutUnmountingTheBrowserHost()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorConversationPanelHost.cs"));

        Assert.Contains("state.ReaderTabForSlot(slot)", source, StringComparison.Ordinal);
        Assert.Contains("ChatConversationPanelState.BrowserSlot => ChatBrowserWebHostElement.ChatBrowserWebHost()", source, StringComparison.Ordinal);
        Assert.Contains(".IsVisible(slot == selected)", source, StringComparison.Ordinal);
        Assert.Contains("state.Close(slot);", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserHostTracksSourceChangesAndOnlyPrunesVerifiedInactiveProfilesOffTheEnvironmentLock()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserWebHost.cs"));
        var pruner = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatBrowserProfileDirectoryPruner.cs"));

        Assert.Contains("await PruneObsoleteProfilesAsync(root, identity)", source, StringComparison.Ordinal);
        Assert.Contains("ChatBrowserProfileIdentity.TryGetGatewayKey(record.Id, out var key)", source, StringComparison.Ordinal);
        Assert.Contains("if (!registeredGateways.Contains(current.GatewayKey))", pruner, StringComparison.Ordinal);
        Assert.Contains("ChatBrowserProfileIdentity.IsGatewayKey(gatewayKey)", pruner, StringComparison.Ordinal);
        Assert.Contains("private static readonly SemaphoreSlim EnvironmentLifecycleGate", source, StringComparison.Ordinal);
        Assert.Contains("await Task.Run(() => DeleteProfileTree(path))", source, StringComparison.Ordinal);
        Assert.Contains("core.SourceChanged +=", source, StringComparison.Ordinal);
        Assert.Contains("tab.RequestedUri = uri.AbsoluteUri;", source, StringComparison.Ordinal);
        Assert.Contains("if (await Launcher.LaunchUriAsync(uri))", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DeferredInlineLinksUseTheSameReaderDispatchAsDirectClicks()
    {
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var openInline = source.IndexOf("bool OpenInlineChatLink", StringComparison.Ordinal);
        Assert.True(openInline >= 0);
        var deferredDispatch = source.IndexOf("_panels.TakeDeferredBrowserOpen()", openInline, StringComparison.Ordinal);
        var preview = source.IndexOf(
            "async Task<ChatMarkdownPreviewResult?> LoadLinkPreviewAsync",
            deferredDispatch, StringComparison.Ordinal);

        Assert.True(openInline >= 0 && deferredDispatch > openInline && preview > deferredDispatch);
        Assert.Contains("ChatLinkReaderPolicy.TryResolveReader", source[openInline..deferredDispatch], StringComparison.Ordinal);
        Assert.Contains("ChatMarkdownLinkActionCallbacks.OpenInlineOrFallback(", source[deferredDispatch..preview], StringComparison.Ordinal);
        Assert.Contains("OpenInlineChatLink,", source[deferredDispatch..preview], StringComparison.Ordinal);
        Assert.Contains("nativeProvider?.ToolDetailsProfileState ?? default", source[openInline..deferredDispatch], StringComparison.Ordinal);
    }

    [Fact]
    public void ReaderPanelsUseStableCurrentCallbacksAndHonorExternalOpenPreference()
    {
        var panel = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ChatLinkReaderPanel.cs"));
        var host = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorConversationPanelHost.cs"));
        var bridge = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "IChatGatewayBridge.cs"));
        var root = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));

        Assert.Contains("new(reader, Props.LinkActions", host, StringComparison.Ordinal);
        Assert.Contains("Props.LinkActions.OpenExternally", panel, StringComparison.Ordinal);
        Assert.Contains("IsLinkReaderMethodAdvertised(\"controlUi.linkPreview\")", bridge, StringComparison.Ordinal);
        Assert.Contains("ChatLinkReaderPolicy.IsPreviewMethodAvailable(", root, StringComparison.Ordinal);
        Assert.DoesNotContain("panelRevision != _panels.Revision", root, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkReaderPreviewRequiresAStillVerifiedProfile()
    {
        var root = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var start = root.IndexOf("bool LinkPreviewSourceCurrent()", StringComparison.Ordinal);
        var end = root.IndexOf("bool CanLoadLinkPreview(Uri uri)", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var sourceCheck = root[start..end];

        Assert.Contains("!panelProfile.IsAvailable", sourceCheck, StringComparison.Ordinal);
        Assert.Contains("nativeProvider.ToolDetailsProfileState != panelProfile", sourceCheck, StringComparison.Ordinal);
    }

    [Fact]
    public void InlineLinkDuringProfileRefresh_IsDeferredWithoutOpeningExternally()
    {
        var root = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var start = root.IndexOf("bool OpenInlineChatLink", StringComparison.Ordinal);
        var end = root.IndexOf("async Task<ChatMarkdownPreviewResult?> LoadLinkPreviewAsync", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var callback = root[start..end];

        Assert.Contains("!currentProfile.IsRefreshing", callback, StringComparison.Ordinal);
        Assert.Contains("currentProfile.IsRetired", callback, StringComparison.Ordinal);
        Assert.Contains("_panels.DeferBrowserOpen(", callback, StringComparison.Ordinal);
        Assert.Contains("nativeProvider.ToolDetailsProfileState != currentProfile", callback, StringComparison.Ordinal);
    }

    [Fact]
    public void BrowserProfileIdentity_UsesGatewayRecordCapturedWithItsOperatorClient()
    {
        var root = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var app = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "App.xaml.cs"));
        var coordinator = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawChatCoordinator.cs"));

        Assert.Contains("nativeProvider?.GatewayBridge.GatewayRecordId", root, StringComparison.Ordinal);
        Assert.DoesNotContain("CurrentApp.Registry?.ActiveGatewayId", root, StringComparison.Ordinal);
        Assert.Contains("_chatCoordinator?.SetOperatorClient(concreteClient, e.GatewayRecordId)", app, StringComparison.Ordinal);
        Assert.Contains("new GatewayClientChatBridge(client, gatewayRecordId: gatewayRecordId)", coordinator, StringComparison.Ordinal);
    }
}
