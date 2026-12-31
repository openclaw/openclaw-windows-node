using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests.Presentation;

/// <summary>
/// Behavior of the settings facade over the real settings manager: snapshot reads, batched
/// single save, typed origin-aware notifications, UI-thread affinity, and disposal.
/// </summary>
public sealed class SettingsStoreTests
{
    private static readonly TimeSpan FormerUpdatedExpiryObservation = TimeSpan.FromSeconds(13);
    private static readonly TimeSpan FolderContextHangGuard =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_FOLDER_CONTEXT_TEST_TIMEOUT_SECONDS"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(60);

    private static OpenClaw.Shared.Mxc.MxcRequestContext FolderContext() => new()
    {
        WindowsDirectory = @"C:\Windows",
        SystemDirectory = @"C:\Windows\System32",
        UserFolders = [],
        ProtectedPaths = [@"D:\Credentials", @"D:\Work\Keys"],
    };

    private static SandboxFolderAccessService FolderService(ISettingsStore store, FakeAppCommands commands)
    {
        var status = new SandboxStatusStore();
        status.Publish(new(true, false, true, [], isolationTier: "base-container", supportsProtectedPathDenies: true));
        // Replace only OS path discovery/admission; exercise the real policy and persistence owners.
        return new(store, commands, status, FolderContext, (_, _, _) => { });
    }

    [Fact]
    public async Task FolderEditCannotPublishItsOldKnownFolderIdentityAfterARefresh()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            settings.SandboxDocumentsAccess = OpenClaw.Shared.SandboxFolderAccess.ReadOnly;
            settings.SaveOrThrow();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var original = FolderContext() with { UserFolders = [new("Documents", @"D:\Original")] };
            var latest = original with { UserFolders = [new("Documents", @"D:\Current")] };
            var calls = 0;
            var folders = new SandboxFolderAccessService(store, new FakeAppCommands(), new SandboxStatusStore(), () =>
            {
                if (Interlocked.Increment(ref calls) != 1) return latest;
                started.TrySetResult();
                finish.Task.WaitAsync(FolderContextHangGuard).GetAwaiter().GetResult();
                return original;
            }, (_, _, _) => { });
            var editing = Task.Run(() => folders.SetAccess(@"D:\Original", OpenClaw.Shared.SandboxFolderAccess.ReadWrite));
            try
            {
                await started.Task.WaitAsync(FolderContextHangGuard);
                await folders.RefreshAsync().WaitAsync(FolderContextHangGuard);
                finish.TrySetResult();
                Assert.True(await editing.WaitAsync(FolderContextHangGuard));
                Assert.Same(latest, folders.ResolvedContext);
                Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadOnly, settings.SandboxDocumentsAccess);
                Assert.Equal(@"D:\Original", Assert.Single(settings.SandboxCustomFolders).Path);
            }
            finally
            {
                finish.TrySetResult();
                await editing.WaitAsync(FolderContextHangGuard);
            }
        }
    }

    [Fact]
    public async Task FolderRefreshInvalidatesFailedInventoryAndRecoversKnownFolderResolution()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            settings.SandboxDocumentsAccess = OpenClaw.Shared.SandboxFolderAccess.ReadOnly;
            settings.SaveOrThrow();
            var context = FolderContext() with { UserFolders = [new("Documents", @"D:\Original", "Offline")] };
            var fail = false;
            var folders = new SandboxFolderAccessService(store, new FakeAppCommands(), new SandboxStatusStore(),
                () => fail ? throw new NotSupportedException("Package inventory unavailable") : context, (_, _, _) => { });
            await folders.EnsureReadyAsync();
            Assert.Empty(folders.CaptureSnapshot()!.Folders);
            context = context with { UserFolders = [new("Documents", @"D:\Recovered")] };
            await folders.RefreshAsync();
            Assert.Equal(@"D:\Recovered", Assert.Single(folders.CaptureSnapshot()!.Folders).Path);
            fail = true;
            await Assert.ThrowsAsync<NotSupportedException>(() => folders.RefreshAsync());
            Assert.False(folders.IsReady);
            Assert.Null(folders.CaptureSnapshot());
            fail = false;
            await folders.EnsureReadyAsync();
            Assert.Equal(@"D:\Recovered", Assert.Single(folders.CaptureSnapshot()!.Folders).Path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderRefreshSupersedesAnOlderCaptureAndNotifiesOtherComposers(bool olderCaptureFails)
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        using (var vm = new OpenClawTray.Chat.ChatComposerViewModel(dispatcher, false))
        {
            settings.SandboxDocumentsAccess = OpenClaw.Shared.SandboxFolderAccess.ReadOnly;
            settings.SaveOrThrow();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource<OpenClaw.Shared.Mxc.MxcRequestContext>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var latest = FolderContext() with { UserFolders = [new("Documents", @"D:\Current")] };
            var folders = new SandboxFolderAccessService(store, new FakeAppCommands(), new SandboxStatusStore(), () =>
            {
                if (Interlocked.Increment(ref calls) != 1) return latest;
                started.TrySetResult();
                return finish.Task.WaitAsync(FolderContextHangGuard).GetAwaiter().GetResult();
            }, (_, _, _) => { });
            using var controller = new OpenClawTray.Chat.ChatFolderAccessController(folders, vm,
                new(null, null, null, null), dispatcher);
            var initializing = controller.InitializeAsync();
            try
            {
                await started.Task.WaitAsync(FolderContextHangGuard);
                settings.SandboxDocumentsAccess = OpenClaw.Shared.SandboxFolderAccess.ReadWrite;
                settings.SaveOrThrow();
                var notifications = 0;
                controller.Changed += () => Interlocked.Increment(ref notifications);
                await folders.RefreshAsync().WaitAsync(FolderContextHangGuard);
                Assert.True(notifications > 0);
                var snapshot = folders.CaptureSnapshot()!;
                Assert.Equal(@"D:\Current", Assert.Single(snapshot.Folders).Path);
                Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, Assert.Single(snapshot.Folders).Access);
                if (olderCaptureFails) finish.TrySetException(new IOException("Obsolete capture failed"));
                else finish.TrySetResult(FolderContext() with { UserFolders = [new("Documents", @"D:\Obsolete")] });
                await initializing.WaitAsync(FolderContextHangGuard);
                Assert.False(controller.HasError);
                Assert.Same(latest, folders.ResolvedContext);
                await folders.EnsureReadyAsync();
                Assert.Equal(@"D:\Current", Assert.Single(folders.CaptureSnapshot()!.Folders).Path);
                Assert.Equal(2, calls);
            }
            finally
            {
                finish.TrySetResult(latest);
                await initializing.WaitAsync(FolderContextHangGuard);
            }
        }
    }

    [Fact]
    public async Task FailedLegacyPresetSaveKeepsFolderCardsOnTheCommittedPolicy()
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        {
            settings.SandboxCustomFolders =
                [new() { Path = @"D:\Work", Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite }];
            settings.SaveOrThrow();
            using var loadedStore = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
            Assert.Equal(@"D:\Work", Assert.Single(loadedStore.Current.SandboxFolders.Custom).Path);
            var folders = FolderService(store, new());
            await folders.EnsureReadyAsync();
            var committed = settings.SandboxPolicies.Capture().Fingerprint;
            new SettingsManager(temp.Path) { NotificationSound = "external edit" }.SaveOrThrow();
            settings.ApplySystemRunPreset(OpenClaw.Shared.SystemRunAccessPreset.Strict);
            settings.Save();
            Assert.Equal(committed, settings.SandboxPolicies.Capture().Fingerprint);
            Assert.Equal(@"D:\Work", Assert.Single(folders.CaptureSnapshot()!.Folders).Path);
            Assert.Equal(committed, store.Current.SystemRunPolicyFingerprint);
            Assert.Throws<SettingsPersistenceConflictException>(() =>
                folders.SetAccess(@"D:\Other", OpenClaw.Shared.SandboxFolderAccess.ReadWrite));
            settings.Load();
            settings.ApplySystemRunPreset(OpenClaw.Shared.SystemRunAccessPreset.Strict);
            settings.SaveOrThrow();
            Assert.Empty(folders.CaptureSnapshot()!.Folders);
            Assert.Empty(new SettingsManager(temp.Path).SandboxCustomFolders);
        }
    }

    [Fact]
    public async Task ExistingProtectedGrantCanBeRepairedWithNoAccessThroughTheRealAdmissionGuard()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            var protectedFolder = Path.Combine(temp.Path, ".ssh");
            Directory.CreateDirectory(protectedFolder);
            settings.SandboxCustomFolders =
                [new() { Path = protectedFolder, Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite }];
            settings.SaveOrThrow();
            var folders = new SandboxFolderAccessService(store, new FakeAppCommands(), new SandboxStatusStore(),
                () => FolderContext() with { ProtectedPaths = [protectedFolder] });
            await folders.EnsureReadyAsync();
            Assert.True(folders.SetAccess(protectedFolder, OpenClaw.Shared.SandboxFolderAccess.NoAccess));
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.NoAccess,
                Assert.Single(new SettingsManager(temp.Path).SandboxCustomFolders).Access);
            Assert.Throws<NotSupportedException>(() =>
                folders.SetAccess(protectedFolder, OpenClaw.Shared.SandboxFolderAccess.ReadWrite));
        }
    }

    [Fact]
    public async Task FolderSelectionPreservesRestrictionsAndInheritedAccessWithoutWritingAndSeesSettingsEdits()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            settings.SandboxCustomFolders =
            [
                new() { Path = @"D:\Work", Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite },
                new() { Path = @"D:\Work\Reference", Access = OpenClaw.Shared.SandboxFolderAccess.ReadOnly },
                new() { Path = @"D:\Work\Private", Access = OpenClaw.Shared.SandboxFolderAccess.NoAccess },
            ];
            settings.SaveOrThrow();
            var commands = new FakeAppCommands();
            var folders = FolderService(store, commands);
            await folders.EnsureReadyAsync();
            var dataPath = Path.Combine(temp.Path, "settings.json");
            var saved = File.ReadAllBytes(dataPath);
            var inherited = folders.Select(@"d:\WORK\Output", out var changed);
            Assert.False(changed);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, inherited.Access);
            Assert.Equal(@"D:\Work", inherited.Source!.Path);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadOnly, folders.Select(@"D:\Work\Reference", out _).Access);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.NoAccess, folders.Select(@"D:\Work\Private", out _).Access);
            Assert.Equal("SandboxPage_NoAccess.Content", folders.Describe(folders.Inspect(@"D:\Work\Keys")));
            Assert.Equal(saved, File.ReadAllBytes(dataPath));
            Assert.Equal(0, commands.NotifySettingsSavedCount);
            var observed = new List<SettingsSnapshot>();
            folders.Changed += (_, args) => observed.Add(args.Snapshot);
            var snapshot = store.Current;
            var edited = OpenClaw.Shared.Mxc.MxcFolderPermissions.SetAccess(snapshot.SandboxFolders.ToData(),
                FolderContext(), @"D:\Work\Reference", OpenClaw.Shared.SandboxFolderAccess.ReadWrite);
            store.Update(null, editor => editor.SetSandboxFolders(snapshot.SystemRunPolicyFingerprint, edited));
            Assert.NotEmpty(observed);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, folders.Inspect(@"D:\Work\Reference").Access);
            var removed = folders.Revoke(@"D:\Work", out changed);
            Assert.True(changed);
            Assert.Contains(@"D:\Work\Reference", removed);
            Assert.Null(folders.Inspect(@"D:\Work\Reference").Access);
            Assert.DoesNotContain(store.Current.SandboxFolders.Custom, entry => entry.Path == @"D:\Work\Reference");
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(@"Please inspect D:\New", true)]
    [InlineData(@"Please inspect D:\New", false)]
    public async Task FolderGrantDoesNotChangeDraftOrOutgoingText(string text, bool accepted)
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        using (var vm = new OpenClawTray.Chat.ChatComposerViewModel(dispatcher, false))
        {
            settings.SaveOrThrow();
            vm.ApplyInputs(new("connected", false,
                new OpenClaw.Chat.ChatThread { Id = "session-1", Title = "Test" },
                [], null, false, [], null, false, false) { Revision = 1 });
            vm.ApplySandboxStatus(new(1, SandboxStatus.Available));
            vm.SetDraft(text);
            var revision = vm.DraftRevision;
            var folders = FolderService(store, new());
            var host = new OpenClawTray.Chat.ChatComposerHostActions(null, null, null, null,
                FolderPickerRequest: () => Task.FromResult<string?>(@"D:\New"));
            using var picker = new OpenClawTray.Chat.ChatFolderAccessController(folders, vm, host, dispatcher);
            await picker.InitializeAsync();
            await picker.PickAsync();

            Assert.False(picker.HasError);
            Assert.Equal(text, vm.Draft);
            Assert.Equal(revision, vm.DraftRevision);
            Assert.Equal(text.Length > 0, vm.CanSend);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite,
                Assert.Single(new SettingsManager(temp.Path).SandboxCustomFolders).Access);
            var port = new FakeChatComposerRuntimePort
            {
                SendMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            port.SendMessageGate.SetResult(accepted);
            using var sender = new OpenClawTray.Chat.ChatComposerController(vm, port, host);
            Assert.Equal(text.Length > 0 && accepted, await sender.SendAsync());
            Assert.Equal(text.Length > 0 ? 1 : 0, port.SendMessageCallCount);
            if (text.Length > 0)
            {
                Assert.Equal(text, port.LastSendMessageCall!.Value.Message);
                Assert.Empty(port.LastSendMessageCall.Value.Attachments);
            }
            Assert.Equal(text.Length > 0 && accepted ? "" : text, vm.Draft);
            Assert.Single(folders.CaptureSnapshot()!.Folders, SandboxFolderAccessService.IsAllowed);
        }
    }

    [Fact]
    public async Task FolderPickerCancelAndFailedSaveDoNotChangeDraftOrCommittedFolders()
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        using (var vm = new OpenClawTray.Chat.ChatComposerViewModel(dispatcher, false))
        {
            settings.SaveOrThrow();
            vm.SetDraft("Unsent");
            vm.ApplySandboxStatus(new(1, SandboxStatus.Available));
            var commands = new FakeAppCommands();
            var folders = FolderService(store, commands);
            Task<string?> selection = Task.FromResult<string?>(null);
            var host = new OpenClawTray.Chat.ChatComposerHostActions(null, null, null, null,
                FolderPickerRequest: () => selection);
            using var controller = new OpenClawTray.Chat.ChatFolderAccessController(folders, vm, host, dispatcher);
            await controller.InitializeAsync();
            var before = store.Current;
            var dataPath = Path.Combine(temp.Path, "settings.json");
            var bytes = File.ReadAllBytes(dataPath);
            await controller.PickAsync();
            Assert.Equal(bytes, File.ReadAllBytes(dataPath));
            Assert.Equal("Unsent", vm.Draft);
            Assert.False(controller.HasError);
            Assert.Null(controller.UpdatedPath);

            var otherWriter = new SettingsManager(temp.Path) { NotificationSound = "external edit" };
            otherWriter.SaveOrThrow();
            bytes = File.ReadAllBytes(dataPath);
            selection = Task.FromResult<string?>(@"D:\New");
            await controller.PickAsync();
            Assert.True(controller.HasError);
            Assert.Contains("SharedFolders_Failed", controller.Notice);
            Assert.Equal("Unsent", vm.Draft);
            Assert.Null(controller.UpdatedPath);
            Assert.Empty(store.Current.SandboxFolders.Custom);
            Assert.Equal(before.SystemRunPolicyFingerprint, store.Current.SystemRunPolicyFingerprint);
            Assert.Equal(bytes, File.ReadAllBytes(dataPath));
            Assert.Equal(0, commands.NotifySettingsSavedCount);
        }
    }

    [Fact]
    public async Task NativePickerResultCommitsAccessAndDisposedResultIsIgnored()
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        using (var vm = new OpenClawTray.Chat.ChatComposerViewModel(dispatcher, false))
        {
            settings.SaveOrThrow();
            vm.ApplySandboxStatus(new(1, SandboxStatus.Available));
            vm.SetDraft("Keep this draft");
            var folders = FolderService(store, new());
            string? revealed = null;
            Task<string?> selection = Task.FromResult<string?>(@"D:\New");
            var host = new OpenClawTray.Chat.ChatComposerHostActions(null, null, null, null,
                SandboxSettingsNavigation: () => revealed = folders.RequestedRevealPath,
                FolderPickerRequest: () => selection);
            using var controller = new OpenClawTray.Chat.ChatFolderAccessController(folders, vm, host, dispatcher);
            await controller.InitializeAsync();
            await controller.PickAsync();
            Assert.False(controller.HasError);
            Assert.Equal("Keep this draft", vm.Draft);
            Assert.Equal(@"D:\New", controller.UpdatedPath);
            controller.OpenSettings(controller.UpdatedPath);
            Assert.Equal(@"D:\New", revealed);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite,
                Assert.Single(new SettingsManager(temp.Path).SandboxCustomFolders).Access);
            var saved = File.ReadAllBytes(Path.Combine(temp.Path, "settings.json"));
            await controller.PickAsync();
            Assert.Null(controller.UpdatedPath);
            Assert.Equal(saved, File.ReadAllBytes(Path.Combine(temp.Path, "settings.json")));
            var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            selection = pending.Task;
            var picking = controller.PickAsync();
            vm.ApplySandboxStatus(new(2, SandboxStatus.Unavailable));
            pending.SetResult(@"D:\Unsupported");
            await picking;
            Assert.True(controller.HasError);
            Assert.Single(store.Current.SandboxFolders.Custom);
            Assert.DoesNotContain("Unsupported", vm.Draft);
            vm.ApplySandboxStatus(new(3, SandboxStatus.Available));
            pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            selection = pending.Task;
            picking = controller.PickAsync();
            controller.Dispose();
            pending.SetResult(@"D:\Late");
            await picking;
            Assert.Equal("Keep this draft", vm.Draft);
            Assert.Single(store.Current.SandboxFolders.Custom);
        }
    }

    [Fact]
    public async Task SharedFolderRemovalRequiresConfirmationThenRevokesSubtreeWithoutEditingDraft()
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        using (var vm = new OpenClawTray.Chat.ChatComposerViewModel(dispatcher, false))
        {
            settings.SandboxCustomFolders =
            [
                new() { Path = @"D:\Work", Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite },
                new() { Path = @"D:\Work\Child", Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite },
            ];
            settings.SaveOrThrow();
            vm.SetDraft(@"Please inspect D:\Work\Child");
            var revision = vm.DraftRevision;
            var folders = FolderService(store, new());
            var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? prompted = null;
            var host = new OpenClawTray.Chat.ChatComposerHostActions(null, null, null, null,
                ConfirmFolderAccessRemovalAsync: path => { prompted = path; return confirmation.Task; });
            using var controller = new OpenClawTray.Chat.ChatFolderAccessController(folders, vm, host, dispatcher);
            await controller.InitializeAsync();
            var file = Path.Combine(temp.Path, "settings.json");
            var saved = File.ReadAllBytes(file);
            var removing = controller.RevokeAsync(@"D:\Work");
            Assert.Equal(@"D:\Work", prompted);
            Assert.False(removing.IsCompleted);
            Assert.Equal(saved, File.ReadAllBytes(file));
            confirmation.SetResult(false);
            await removing;
            Assert.Equal(saved, File.ReadAllBytes(file));
            Assert.Null(controller.UpdatedPath);
            Assert.False(controller.HasError);
            confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            removing = controller.RevokeAsync(@"D:\Work");
            confirmation.SetResult(true);
            await removing;
            Assert.False(controller.HasError);
            Assert.Equal(@"D:\Work", controller.UpdatedPath);
            Assert.Null(folders.Inspect(@"D:\Work\Child").Access);
            Assert.DoesNotContain(store.Current.SandboxFolders.Custom, row => row.Path == @"D:\Work\Child");
            Assert.Equal(@"Please inspect D:\Work\Child", vm.Draft);
            Assert.Equal(revision, vm.DraftRevision);
            Assert.DoesNotContain(folders.CaptureSnapshot()!.Folders, SandboxFolderAccessService.IsAllowed);
            confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            removing = controller.RevokeAsync(@"D:\Work");
            confirmation.SetResult(false);
            await removing;
            Assert.Equal(@"D:\Work", controller.UpdatedPath);
            // test-timing-exception: observe past the removed 12-second expiration, not a readiness delay.
            await Task.Delay(FormerUpdatedExpiryObservation);
            Assert.Equal(@"D:\Work", controller.UpdatedPath);
            settings.NotificationSound = "different";
            settings.SaveOrThrow();
            Assert.Equal(@"D:\Work", controller.UpdatedPath);
            folders.SetAccess(@"D:\Replacement", OpenClaw.Shared.SandboxFolderAccess.ReadWrite);
            Assert.Null(controller.UpdatedPath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderRemovalWithoutConfirmationOrWithFailedPersistenceNeverReportsSuccess(bool confirm)
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        using (var vm = new OpenClawTray.Chat.ChatComposerViewModel(dispatcher, false))
        {
            settings.SandboxCustomFolders =
                [new() { Path = @"D:\Work", Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite }];
            settings.SaveOrThrow();
            var folders = FolderService(store, new());
            var host = new OpenClawTray.Chat.ChatComposerHostActions(null, null, null, null,
                ConfirmFolderAccessRemovalAsync: confirm ? _ => Task.FromResult(true) : null);
            using var controller = new OpenClawTray.Chat.ChatFolderAccessController(folders, vm, host, dispatcher);
            await controller.InitializeAsync();
            if (confirm)
                new SettingsManager(temp.Path) { NotificationSound = "external edit" }.SaveOrThrow();
            var file = Path.Combine(temp.Path, "settings.json");
            var saved = File.ReadAllBytes(file);
            await controller.RevokeAsync(@"D:\Work");
            Assert.True(controller.HasError);
            Assert.Null(controller.UpdatedPath);
            Assert.Equal(saved, File.ReadAllBytes(file));
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, folders.Inspect(@"D:\Work").Access);
            var error = controller.Notice;
            controller.SetFoldersExpanded(false);
            await controller.InitializeAsync();
            controller.OpenSettings();
            Assert.True(controller.HasError);
            Assert.Equal(error, controller.Notice);
        }
    }

    [Fact]
    public async Task FolderPresentationUsesOnePolicySnapshotForSavedAndSelectedInheritedPaths()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            settings.SandboxCustomFolders =
                [new() { Path = @"D:\Work", Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite }];
            settings.SaveOrThrow();
            var folders = FolderService(store, new());
            await folders.EnsureReadyAsync();
            var before = folders.CaptureSnapshot()!;
            folders.SetAccess(@"D:\Work\Child", OpenClaw.Shared.SandboxFolderAccess.NoAccess);
            var after = folders.CaptureSnapshot()!;
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, before.Inspect(@"D:\Work\Child").Access);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.NoAccess, after.Inspect(@"D:\Work\Child").Access);
            Assert.Equal("SandboxPage_NoAccess.Content", folders.Describe(after.Inspect(@"D:\Work\Child")));
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.NoAccess,
                Assert.Single(after.Folders, row => row.Path == @"D:\Work\Child").Access);
            Assert.Contains(after.Inspect(@"D:\Work").Exceptions, row =>
                row.Path == @"D:\Work\Child" && row.Access == OpenClaw.Shared.SandboxFolderAccess.NoAccess);
        }
    }

    [Fact]
    public async Task FolderUpgradeRefreshesKnownFolderIdentityInsteadOfGrantingItsRedirectedReplacement()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            settings.SandboxDocumentsAccess = OpenClaw.Shared.SandboxFolderAccess.ReadOnly;
            settings.SaveOrThrow();
            var context = FolderContext() with { UserFolders = [new("Documents", @"D:\Original")] };
            var status = new SandboxStatusStore();
            var folders = new SandboxFolderAccessService(store, new FakeAppCommands(), status,
                () => context, (_, _, _) => { });
            await folders.EnsureReadyAsync();
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadOnly, folders.Inspect(@"D:\Original").Access);
            context = context with { UserFolders = [new("Documents", @"D:\Redirected")] };
            folders.SetAccess(@"D:\Original", OpenClaw.Shared.SandboxFolderAccess.ReadWrite);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadOnly, settings.SandboxDocumentsAccess);
            Assert.Equal(@"D:\Original", Assert.Single(settings.SandboxCustomFolders).Path);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadOnly, folders.Inspect(@"D:\Redirected").Access);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, folders.Inspect(@"D:\Original").Access);
        }
    }

    [Fact]
    public void FolderEditPersistsAndPublishesOnlyFolderFieldsAndRejectsStalePolicy()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            store.Update(null, editor => editor.NotificationSound = "keep");
            var before = store.Current;
            var edited = before.SandboxFolders.ToData();
            edited.SandboxCustomFolders = [new() { Path = @"D:\Work", Access = OpenClaw.Shared.SandboxFolderAccess.ReadWrite }];
            edited.SandboxDocumentsAccess = OpenClaw.Shared.SandboxFolderAccess.ReadWrite;
            edited.SandboxDesktopAccess = OpenClaw.Shared.SandboxFolderAccess.ReadOnly;
            edited.SandboxDownloadsAccess = OpenClaw.Shared.SandboxFolderAccess.NoAccess;
            edited.NotificationSound = "do not copy";
            store.Update(null, editor => editor.SetSandboxFolders(before.SystemRunPolicyFingerprint, edited));
            Assert.Equal("keep", settings.NotificationSound);
            Assert.Equal(@"D:\Work", Assert.Single(store.Current.SandboxFolders.Custom).Path);
            var reloaded = new SettingsManager(temp.Path);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, Assert.Single(reloaded.SandboxCustomFolders).Access);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadWrite, reloaded.SandboxDocumentsAccess);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.ReadOnly, reloaded.SandboxDesktopAccess);
            Assert.Equal(OpenClaw.Shared.SandboxFolderAccess.NoAccess, reloaded.SandboxDownloadsAccess);
            Assert.NotEqual(before.SystemRunPolicyFingerprint, store.Current.SystemRunPolicyFingerprint);
            var bytes = File.ReadAllBytes(Path.Combine(temp.Path, "settings.json"));
            Assert.Throws<SettingsPersistenceConflictException>(() =>
                store.Update(null, editor => editor.SetSandboxFolders(before.SystemRunPolicyFingerprint, before.SandboxFolders.ToData())));
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(temp.Path, "settings.json")));
            Assert.Equal(@"D:\Work", Assert.Single(store.Current.SandboxFolders.Custom).Path);
            Assert.Empty(before.SandboxFolders.Custom);
        }
    }
    [Fact]
    public void HostedSetupInitializesBalancedOnceAndPreservesCustomEditsAcrossResume()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            var setup = new SetupSettingsWriter(store);
            setup.Apply(new Dictionary<string, bool>(), OpenClaw.Shared.SystemRunAccessPreset.Balanced, initializationOnly: true);
            Assert.Equal(OpenClaw.Shared.SystemRunFilesystemScope.UserFilesReadOnly, settings.SystemRunFilesystemScope);
            Assert.True(settings.SystemRunAllowOutbound);
            Assert.Empty(settings.SandboxCustomFolders);
            settings.SystemRunFilesystemScope = OpenClaw.Shared.SystemRunFilesystemScope.SelectedFolders;
            settings.SandboxCustomFolders =
                [new() { Path = @"C:\selected", Access = OpenClaw.Shared.SandboxFolderAccess.ReadOnly }];
            settings.SandboxClipboard = OpenClaw.Shared.SandboxClipboardMode.Both;
            settings.SaveOrThrow();
            var fingerprint = settings.SystemRunPolicyFingerprint;
            setup.Apply(new Dictionary<string, bool>(), OpenClaw.Shared.SystemRunAccessPreset.Balanced, initializationOnly: true);
            Assert.Equal(fingerprint, settings.SystemRunPolicyFingerprint);
            var resumed = new SetupSettingsWriter(store);
            resumed.Apply(new Dictionary<string, bool>(), OpenClaw.Shared.SystemRunAccessPreset.Balanced, initializationOnly: true);
            Assert.Equal(fingerprint, settings.SystemRunPolicyFingerprint);
        }
    }

    [Fact]
    public void HostedSetupExplicitPresetRejectsStalePermissionIntentBeforeOtherWrites()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            var setup = new SetupSettingsWriter(store);
            settings.SandboxCustomFolders =
                [new() { Path = @"C:\selected", Access = OpenClaw.Shared.SandboxFolderAccess.ReadOnly }];
            settings.SaveOrThrow();
            var fingerprint = settings.SystemRunPolicyFingerprint;
            var nodeMode = settings.EnableNodeMode;
            Assert.Throws<InvalidOperationException>(() => setup.Apply(
                new Dictionary<string, bool> { ["EnableNodeMode"] = !nodeMode },
                OpenClaw.Shared.SystemRunAccessPreset.Open));
            Assert.Equal(nodeMode, settings.EnableNodeMode);
            Assert.Equal(fingerprint, settings.SystemRunPolicyFingerprint);
        }
    }

    [Fact]
    public async Task HostedSetupSerializesWithBackgroundSettingsMutationWithoutLosingUnrelatedFields()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        using (var release = new ManualResetEventSlim())
        {
            var timeout = TimeSpan.FromSeconds(5);
            // The holder must outlast the writer-start wait plus the 150 ms window, so only the
            // test's release can end it. A self-release would complete it during that window.
            var holderTimeout = timeout * 2;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var path = Path.Combine(temp.Path, "settings.json");
            File.WriteAllText(path, """{"UnrelatedSentinel":"keep"}""");
            settings.Load();
            var setup = new SetupSettingsWriter(store);
            // Both writers block in production code, so they must not depend on available pool workers.
            var background = Task.Factory.StartNew(() => store.Update(null, editor =>
            {
                editor.NotificationSound = "background";
                entered.SetResult();
                if (!release.Wait(holderTimeout))
                    throw new TimeoutException("The background settings writer was not released.");
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task? writing = null;
            Exception? failure = null;
            try
            {
                var ready = await Task.WhenAny(entered.Task, background).WaitAsync(timeout);
                await ready;
                writing = Task.Factory.StartNew(() =>
                {
                    writingStarted.SetResult();
                    setup.Apply(new Dictionary<string, bool> { ["NodeCameraEnabled"] = false });
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var started = await Task.WhenAny(writingStarted.Task, writing).WaitAsync(timeout);
                await started;
                Assert.False(background.IsCompleted);
                Assert.NotSame(writing, await Task.WhenAny(writing, Task.Delay(150)));
                Assert.False(background.IsCompleted);
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }
            finally
            {
                release.Set();
                // Join both workers before the fixtures are disposed. After an earlier failure, a
                // worker fault is secondary and must not replace that failure.
                var workers = Task.WhenAll(background, writing ?? Task.CompletedTask);
                if (failure is null)
                {
                    await workers;
                }
                else
                {
                    await Task.WhenAny(workers);
                    _ = workers.Exception;
                }
            }
            var saved = new SettingsManager(temp.Path);
            Assert.Equal("background", saved.NotificationSound);
            Assert.False(saved.NodeCameraEnabled);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("keep", json.RootElement.GetProperty("UnrelatedSentinel").GetString());
        }
    }

    [Fact]
    public void HostedSetupRejectsSameFieldConflictBeforeMutatingOtherFields()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            var setup = new SetupSettingsWriter(store);
            store.Update(null, editor => editor.NodeCameraEnabled = false);
            var before = File.ReadAllBytes(Path.Combine(temp.Path, "settings.json"));
            Assert.Throws<InvalidOperationException>(() => setup.Apply(new Dictionary<string, bool>
            { ["EnableNodeMode"] = true, ["NodeCameraEnabled"] = true }));
            Assert.False(settings.EnableNodeMode);
            Assert.False(settings.NodeCameraEnabled);
            Assert.Equal(before, File.ReadAllBytes(Path.Combine(temp.Path, "settings.json")));
        }
    }

    [Fact]
    public void StaleSettingsInstanceCannotOverwriteAnotherWriterAndFailedUpdateRollsBack()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            store.Update(null, editor => editor.GlobalHotkeyEnabled = true);
            var other = new SettingsManager(temp.Path);
            other.NotificationSound = "other-writer";
            other.SaveOrThrow();
            var before = File.ReadAllBytes(Path.Combine(temp.Path, "settings.json"));
            Assert.Throws<SettingsPersistenceConflictException>(() => store.Update(null, editor => editor.GlobalHotkeyEnabled = false));
            Assert.True(settings.GlobalHotkeyEnabled);
            Assert.Equal(before, File.ReadAllBytes(Path.Combine(temp.Path, "settings.json")));
            settings.Load();
            store.Update(null, editor => editor.GlobalHotkeyEnabled = false);
            Assert.Equal("other-writer", settings.NotificationSound);
            Assert.False(settings.GlobalHotkeyEnabled);
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    public void UnchangedInvalidSettingsJsonCanBeReplaced(string invalidJson)
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "settings.json");
        File.WriteAllText(path, invalidJson);
        var settings = new SettingsManager(temp.Path)
        {
            NotificationSound = "recovered"
        };

        settings.SaveOrThrow();

        var reloaded = new SettingsManager(temp.Path);
        Assert.Equal("recovered", reloaded.NotificationSound);
    }

    private static SettingsStore NewStore(out SettingsManager settings, out RecordingUiDispatcher dispatcher, out TempDir temp)
    {
        temp = new TempDir();
        settings = new SettingsManager(temp.Path);
        dispatcher = new RecordingUiDispatcher();
        return new SettingsStore(settings, dispatcher);
    }

    [Fact]
    public void Current_ReflectsUnderlyingSettings_AndVersion()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            settings.GlobalHotkeyEnabled = true;
            settings.NotificationSound = "Subtle";

            var snapshot = store.Current;

            Assert.True(snapshot.GlobalHotkeyEnabled);
            Assert.Equal("Subtle", snapshot.NotificationSound);
            Assert.Equal(0, snapshot.Version);
        }
    }

    [Fact]
    public void Update_MutatesAndPersists_Once()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            var saves = 0;
            settings.Saved += (_, _) => saves++;

            store.Update(store.CreateOrigin(), e =>
            {
                e.GlobalHotkeyEnabled = true;
                e.NotifyHealth = true;
            });

            Assert.True(settings.GlobalHotkeyEnabled);
            Assert.True(settings.NotifyHealth);
            Assert.Equal(1, saves);
        }
    }

    [Fact]
    public void Update_RaisesChangedOnce_WithOriginAndUpdatedSnapshot()
    {
        using var store = NewStore(out _, out _, out var temp);
        using (temp)
        {
            var origin = store.CreateOrigin();
            SettingsChangedEventArgs? args = null;
            store.Changed += (_, changed) => args = changed;

            store.Update(origin, e => e.GlobalHotkeyEnabled = true);

            Assert.NotNull(args);
            Assert.Same(origin, args!.Origin);
            Assert.True(args.Snapshot.GlobalHotkeyEnabled);
            Assert.Equal(1, args.Version);
        }
    }

    [Fact]
    public void Update_DoesNotEchoChangedToSelf()
    {
        using var store = NewStore(out _, out _, out var temp);
        using (temp)
        {
            var origin = store.CreateOrigin();
            var visibleChanges = 0;
            store.Changed += (_, args) =>
            {
                if (!ReferenceEquals(args.Origin, origin))
                {
                    visibleChanges++;
                }
            };

            store.Update(origin, e => e.GlobalHotkeyEnabled = true);

            Assert.Equal(0, visibleChanges);
        }
    }

    [Fact]
    public void ExternalSave_RaisesChangedWithNullOrigin()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            SettingsChangedEventArgs? args = null;
            store.Changed += (_, changed) => args = changed;

            settings.GlobalHotkeyEnabled = true;
            settings.Save();

            Assert.NotNull(args);
            Assert.Null(args!.Origin);
            Assert.True(args.Snapshot.GlobalHotkeyEnabled);
            Assert.Equal(1, args.Version);
        }
    }

    [Fact]
    public void ExternalSave_OffUiThread_IsMarshaledThroughDispatcher()
    {
        using var store = NewStore(out var settings, out var dispatcher, out var temp);
        using (temp)
        {
            dispatcher.HasThreadAccess = false;
            dispatcher.RunEnqueuedImmediately = false;
            SettingsChangedEventArgs? args = null;
            store.Changed += (_, changed) => args = changed;

            settings.Save();

            Assert.Null(args);
            Assert.Equal(1, dispatcher.EnqueuedCount);

            dispatcher.FlushPending();
            Assert.NotNull(args);
            Assert.Equal(1, args!.Version);
        }
    }

    [Fact]
    public void Update_ThrowingEdit_DoesNotLeakOrigin_ToLaterExternalSave()
    {
        using var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            SettingsChangedEventArgs? args = null;
            store.Changed += (_, changed) => args = changed;

            Assert.Throws<InvalidOperationException>(() =>
                store.Update(store.CreateOrigin(), _ => throw new InvalidOperationException("boom")));

            settings.Save();

            Assert.NotNull(args);
            Assert.Null(args!.Origin);
            Assert.Equal(1, args.Version);
        }
    }

    [Fact]
    public void Dispose_Unsubscribes_FromSettingsManager()
    {
        var store = NewStore(out var settings, out _, out var temp);
        using (temp)
        {
            var changed = 0;
            store.Changed += (_, _) => changed++;

            store.Dispose();
            settings.Save();

            Assert.Equal(0, changed);
        }
    }
}
