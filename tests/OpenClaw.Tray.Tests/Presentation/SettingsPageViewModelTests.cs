using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests.Presentation;

/// <summary>
/// Characterization of the Settings page's save behavior, now owned by
/// <see cref="SettingsPageViewModel"/>: each bound property writes the correct settings field,
/// preserves the mutate -> save -> notify contract, flashes the saved indicator, keeps the two
/// chat side effects, and does not echo/re-persist on external changes. Toggle tests flip relative
/// to the loaded value so they hold regardless of a field's default.
/// </summary>
public sealed class SettingsPageViewModelTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_STARTUP_TEST_TIMEOUT_SECONDS"), out var seconds)
            && seconds > 0 ? seconds : 30);

    private static SettingsPageViewModel NewVm(
        out SettingsManager settings,
        out FakeAppCommands appCommands,
        out RecordingUiDispatcher dispatcher,
        out TempDir temp)
    {
        temp = new TempDir();
        settings = new SettingsManager(temp.Path);
        appCommands = new FakeAppCommands();
        dispatcher = new RecordingUiDispatcher();
        var store = new SettingsStore(settings, dispatcher);
        return new SettingsPageViewModel(store, appCommands);
    }

    [Fact]
    public void Activate_LoadsCurrentSettings()
    {
        var vm = NewVm(out var settings, out _, out _, out var temp);
        using (temp)
        {
            settings.GlobalHotkeyEnabled = true;
            settings.AppTheme = "Dark";
            settings.NotifyBuild = false;

            vm.Activate(null);

            Assert.True(vm.GlobalHotkeyEnabled);
            Assert.Equal("Dark", vm.AppTheme);
            Assert.False(vm.NotifyBuild);
        }
    }

    [Fact]
    public void TogglingBool_PersistsField_AndNotifiesOnce_AndFlashesSaved()
    {
        var vm = NewVm(out var settings, out var appCommands, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);
            var savedFlashes = 0;
            vm.SavedIndicated += (_, _) => savedFlashes++;

            var target = !vm.GlobalHotkeyEnabled;
            vm.GlobalHotkeyEnabled = target;

            Assert.Equal(target, settings.GlobalHotkeyEnabled);    // persisted the right field
            Assert.Equal(1, appCommands.NotifySettingsSavedCount); // notified exactly once (no echo)
            Assert.Equal(1, savedFlashes);
        }
    }

    [Fact]
    public void ShowDiagnostics_WritesOverride_NotEffectiveOnly()
    {
        var vm = NewVm(out var settings, out _, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);

            var target = !vm.ShowDiagnostics;
            vm.ShowDiagnostics = target;

            Assert.Equal((bool?)target, settings.ShowDiagnosticsOverride);
        }
    }

    [Fact]
    public void AppTheme_And_NotificationSound_PersistStringTag()
    {
        var vm = NewVm(out var settings, out _, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);

            vm.AppTheme = "Light";
            vm.NotificationSound = "Subtle";

            Assert.Equal("Light", settings.AppTheme);
            Assert.Equal("Subtle", settings.NotificationSound);
        }
    }

    [Fact]
    public void AutoStart_AppliedThroughAppCommand_FlashesSavedOnlyOnSuccess()
    {
        var vm = NewVm(out _, out var appCommands, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);
            var savedFlashes = 0;
            vm.SavedIndicated += (_, _) => savedFlashes++;

            var target = !vm.AutoStart;
            vm.AutoStart = target;

            // Routed through the app command that owns the save -> OS-write -> notify ordering.
            // With a completed (successful) task, the saved flash runs after the awaited apply.
            Assert.Equal((bool?)target, appCommands.AutoStartApplied);
            Assert.Equal(1, appCommands.AutoStartApplyCount);
            Assert.NotNull(appCommands.LastAutoStartOrigin);
            Assert.Equal(0, appCommands.NotifySettingsSavedCount);
            Assert.Equal(1, savedFlashes);
        }
    }

    [Fact]
    public void AutoStart_OsWriteFailure_DoesNotFlashSaved()
    {
        var vm = NewVm(out var settings, out var appCommands, out _, out var temp);
        using (temp)
        {
            appCommands.AutoStartResult = false; // simulate the OS registration failing
            vm.Activate(null);
            var savedFlashes = 0;
            vm.SavedIndicated += (_, _) => savedFlashes++;

            var effectiveValue = settings.AutoStart;
            vm.AutoStart = !vm.AutoStart;

            Assert.Equal(1, appCommands.AutoStartApplyCount);
            Assert.Equal(0, savedFlashes); // no confirmation when the apply reports failure
            Assert.Equal(effectiveValue, vm.AutoStart);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoStart_UnrelatedSaveBeforeOffCommitDoesNotHideRemovalFailure(bool queueNotification)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = true };
        settings.SaveOrThrow();
        using var store = new SettingsStore(settings, dispatcher);
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(true),
            ApplyToggle = (origin, requested) =>
            {
                // The Windows gate has not yet admitted this toggle.
                store.Update(null, edit => edit.ShowDesktopCompanion = !settings.ShowDesktopCompanion);
                return AutoStartSettingsApplier.ApplyToggleAsync(requested, () => settings.AutoStart,
                    enabled => store.Update(origin, edit => edit.AutoStart = enabled),
                    _ => throw new AutoStartRefusedException("Task survived"), _ => Task.FromResult(false));
            },
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        var saved = 0;
        vm.SavedIndicated += (_, _) => saved++;
        dispatcher.HasThreadAccess = !queueNotification;
        dispatcher.RunEnqueuedImmediately = false;
        vm.AutoStart = false;
        dispatcher.FlushPending();
        Assert.False(new SettingsManager(temp.Path).AutoStart);
        Assert.False(vm.AutoStart);
        Assert.True(vm.AutoStartRemovalFailed);
        Assert.Equal(0, saved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutoStart_ConflictingOnRechecksRemovalWhenOffRemains(bool stillRegistered)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = false };
        settings.SaveOrThrow();
        using var store = new SettingsStore(settings, dispatcher);
        var checks = 0;
        var attempts = 0;
        var writes = 0;
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(++checks == 1 || stillRegistered),
            ApplyToggle = (origin, requested) => AutoStartSettingsApplier.ApplyToggleAsync(
                requested, () => settings.AutoStart,
                enabled => { attempts++; store.Update(origin, edit => edit.AutoStart = enabled); },
                _ => { writes++; return Task.CompletedTask; }, _ => Task.FromResult(true)),
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        Assert.True(vm.AutoStartRemovalFailed);
        var saved = 0;
        vm.SavedIndicated += (_, _) => saved++;
        var other = new SettingsManager(temp.Path) { NotifyBuild = !settings.NotifyBuild };
        other.SaveOrThrow();
        vm.AutoStart = true;
        Assert.Equal(2, attempts);
        Assert.True(settings.HasPersistenceConflict);
        Assert.False(new SettingsManager(temp.Path).AutoStart);
        Assert.False(vm.AutoStart);
        Assert.Equal(0, writes);
        Assert.Equal(0, saved);
        Assert.Equal(2, checks);
        Assert.Equal(stillRegistered, vm.AutoStartRemovalFailed);
    }

    [Fact]
    public async Task AutoStart_UnconfirmedOffSurfacesRetryEvenWhenOffWasSaved()
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = true };
        using var store = new SettingsStore(settings, dispatcher);
        var commands = new SelfWritingAppCommands(store)
        {
            AutoStartResult = false,
            CheckAutoStartRemovalPending = () => Task.FromResult(true),
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        var saved = 0;
        vm.SavedIndicated += (_, _) => saved++;

        vm.AutoStart = false;

        Assert.False(new SettingsManager(temp.Path).AutoStart);
        Assert.Equal(0, saved);
        Assert.Contains(nameof(vm.AutoStartRemovalFailed), changes);
        Assert.True(vm.AutoStartRemovalFailed);
        Assert.False(vm.AutoStart);

        vm.Deactivate();
        using var reopened = new SettingsPageViewModel(store, commands);
        reopened.Activate(null);
        Assert.True(reopened.AutoStartRemovalFailed);
        reopened.SavedIndicated += (_, _) => saved++;

        await reopened.RetryAutoStartRemovalAsync();
        Assert.True(reopened.AutoStartRemovalFailed);
        Assert.Equal(0, saved);

        commands.AutoStartResult = true;
        await reopened.RetryAutoStartRemovalAsync();
        Assert.False(reopened.AutoStartRemovalFailed);
        Assert.False(new SettingsManager(temp.Path).AutoStart);
        Assert.Equal(1, store.Current.Version); // Only the original toggle saved.
        Assert.Equal(0, saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoStart_RetryChecksDiskAfterAdmissionWithoutSaving(bool otherWriterEnabled)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = false };
        settings.SaveOrThrow();
        using var store = new SettingsStore(settings, dispatcher);
        using var gate = new SemaphoreSlim(0, 1);
        var removals = 0;
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(true),
            RetryRemoval = () => AutoStartSettingsApplier.RetryRemovalAsync(gate, settings.ReadAutoStartForRetry,
                _ => { removals++; return Task.CompletedTask; }),
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        Assert.True(vm.AutoStartRemovalFailed);
        var retry = vm.RetryAutoStartRemovalAsync();
        Assert.False(retry.IsCompleted);
        if (otherWriterEnabled)
            new SettingsManager(temp.Path) { AutoStart = true }.SaveOrThrow();
        var file = Path.Combine(temp.Path, "settings.json");
        var before = File.ReadAllBytes(file);
        gate.Release();
        await retry.WaitAsync(StartupTimeout);
        Assert.Equal(otherWriterEnabled ? 0 : 1, removals);
        Assert.Equal(otherWriterEnabled, settings.HasPersistenceConflict);
        Assert.Equal(otherWriterEnabled, vm.AutoStartRemovalFailed);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(1, store.Current.Version);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutoStart_ConcurrentWriterDuringRemovalIsNotBlockedAndWarningTracksWindows(bool stillRegistered)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = false };
        settings.SaveOrThrow();
        using var store = new SettingsStore(settings, dispatcher);
        using var gate = new SemaphoreSlim(1, 1);
        var registered = true;
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(registered),
            RetryRemoval = () => AutoStartSettingsApplier.RetryRemovalAsync(gate, settings.ReadAutoStartForRetry,
                async _ =>
                {
                    // An independent thread must be able to take the file lease
                    // before this simulated Windows operation can finish.
                    await Task.Run(() =>
                    {
                        var other = new SettingsManager(temp.Path) { NotifyBuild = !settings.NotifyBuild };
                        other.SaveOrThrow();
                    }).WaitAsync(StartupTimeout);
                    registered = stillRegistered;
                }),
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        Assert.True(vm.AutoStartRemovalFailed);
        await vm.RetryAutoStartRemovalAsync().WaitAsync(StartupTimeout);
        Assert.True(settings.HasPersistenceConflict);
        Assert.Equal(stillRegistered, vm.AutoStartRemovalFailed);
        Assert.Equal(1, store.Current.Version);
        Assert.NotEqual(settings.NotifyBuild, new SettingsManager(temp.Path).NotifyBuild);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AutoStart_RetryQueuedBehindRefreshOnlyRemovesWhileOff(bool newerOn, bool queueNotification)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = false };
        settings.SaveOrThrow();
        using var store = new SettingsStore(settings, dispatcher);
        using var gate = new SemaphoreSlim(1, 1);
        var removals = new List<bool>();
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(true),
            RetryRemoval = () => AutoStartSettingsApplier.RetryRemovalAsync(gate, settings.ReadAutoStartForRetry,
                enabled => { removals.Add(enabled); return Task.CompletedTask; }),
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        var saved = 0;
        vm.SavedIndicated += (_, _) => saved++;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = AutoStartSettingsApplier.ApplyLatestAsync(gate, () => settings.AutoStart, _ => release.Task);
        var retry = vm.RetryAutoStartRemovalAsync();
        try
        {
            Assert.False(retry.IsCompleted);
            if (newerOn)
            {
                dispatcher.HasThreadAccess = !queueNotification;
                dispatcher.RunEnqueuedImmediately = false;
                settings.AutoStart = true;
                settings.Save();
            }
        }
        finally { release.SetResult(); }
        await Task.WhenAll(refresh, retry).WaitAsync(StartupTimeout);

        if (newerOn) Assert.Empty(removals);
        else Assert.False(Assert.Single(removals));
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(newerOn, new SettingsManager(temp.Path).AutoStart);
        Assert.Equal(newerOn, vm.AutoStart);
        Assert.Equal(newerOn ? 2 : 1, store.Current.Version);
        Assert.False(vm.AutoStartRemovalFailed);
        Assert.Equal(0, saved);
    }

    [Fact]
    public async Task AutoStart_RetryDoesNotSupersedeAnExplicitOnWaitingToSave()
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = false };
        using var store = new SettingsStore(settings, dispatcher);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(true),
            ApplyToggle = async (origin, value) =>
            {
                await release.Task;
                store.Update(origin, edit => edit.AutoStart = value);
                return true;
            },
            RetryRemoval = () => throw new InvalidOperationException("Retry must not override the pending On"),
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        vm.SavedIndicated += (_, _) => saved.SetResult();
        Assert.True(vm.AutoStartRemovalFailed);
        vm.AutoStart = true;
        Assert.False(store.Current.AutoStart);
        try { await vm.RetryAutoStartRemovalAsync(); }
        finally { release.SetResult(); }
        await saved.Task.WaitAsync(StartupTimeout);
        Assert.True(new SettingsManager(temp.Path).AutoStart);
        Assert.False(vm.AutoStartRemovalFailed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AutoStart_NewerOnSuppressesLateRemovalWarningAndRetry(bool queueNotification, bool succeeds)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = false };
        settings.SaveOrThrow();
        using var store = new SettingsStore(settings, dispatcher);
        using var gate = new SemaphoreSlim(1, 1);
        var removal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var commands = new SelfWritingAppCommands(store)
        {
            RetryRemoval = () => AutoStartSettingsApplier.RetryRemovalAsync(gate, settings.ReadAutoStartForRetry,
                _ => { calls++; return removal.Task; }),
            CheckAutoStartRemovalPending = () => Task.FromResult(true),
        };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        var saved = 0;
        vm.SavedIndicated += (_, _) => saved++;
        Assert.True(vm.AutoStartRemovalFailed);
        var retry = vm.RetryAutoStartRemovalAsync();
        Assert.False(retry.IsCompleted);
        Assert.Equal(1, calls);
        dispatcher.HasThreadAccess = !queueNotification;
        dispatcher.RunEnqueuedImmediately = false;
        settings.AutoStart = true;
        settings.Save();
        if (succeeds) removal.SetResult();
        else removal.SetException(new AutoStartRefusedException("Task survived"));
        await retry;
        Assert.True(vm.AutoStart);
        Assert.False(vm.AutoStartRemovalFailed);
        Assert.Equal(0, saved);
        dispatcher.FlushPending();
        await vm.RetryAutoStartRemovalAsync();
        Assert.Equal(1, calls);
        Assert.True(new SettingsManager(temp.Path).AutoStart);
        Assert.Equal(2, store.Current.Version);
    }

    [Fact]
    public async Task AutoStart_QueuedOnMakesTheExistingRetryInert()
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher { HasThreadAccess = false, RunEnqueuedImmediately = false };
        var settings = new SettingsManager(temp.Path) { AutoStart = false };
        using var store = new SettingsStore(settings, dispatcher);
        var commands = new SelfWritingAppCommands(store) { CheckAutoStartRemovalPending = () => Task.FromResult(true) };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        Assert.True(vm.AutoStartRemovalFailed);
        settings.AutoStart = true;
        settings.Save();
        await vm.RetryAutoStartRemovalAsync();
        Assert.True(vm.AutoStart);
        Assert.False(vm.AutoStartRemovalFailed);
        dispatcher.FlushPending();
        Assert.True(vm.AutoStart);
        Assert.False(vm.AutoStartRemovalFailed);
        Assert.True(new SettingsManager(temp.Path).AutoStart);
        Assert.Equal(1, store.Current.Version);
    }

    [Fact]
    public void AutoStart_ExternalSaveRechecksAfterWindowsCleanupWithoutChangingThePreference()
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = true };
        using var store = new SettingsStore(settings, dispatcher);
        var registered = true;
        var commands = new SelfWritingAppCommands(store) { CheckAutoStartRemovalPending = () => Task.FromResult(registered) };
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        store.Update(null, edit => edit.AutoStart = false);
        Assert.True(vm.AutoStartRemovalFailed);
        registered = false;
        commands.NotifySettingsSaved();
        Assert.False(vm.AutoStartRemovalFailed);

        var stale = new TaskCompletionSource<bool>();
        commands.CheckAutoStartRemovalPending = () => stale.Task;
        commands.NotifySettingsSaved();
        commands.CheckAutoStartRemovalPending = () => Task.FromResult(true);
        commands.NotifySettingsSaved();
        stale.SetResult(false);
        Assert.True(vm.AutoStartRemovalFailed);
        Assert.Equal(1, store.Current.Version);
        Assert.False(new SettingsManager(temp.Path).AutoStart);
    }

    [Fact]
    public void SelfWrite_AutoStartOrMute_DoesNotTriggerExternalReload()
    {
        using var temp = new TempDir();
        var settings = new SettingsManager(temp.Path);
        var dispatcher = new RecordingUiDispatcher();
        var store = new SettingsStore(settings, dispatcher);
        var appCommands = new SelfWritingAppCommands(store);
        var vm = new SettingsPageViewModel(store, appCommands);

        vm.Activate(null);
        var externalChanges = 0;
        vm.ExternalChanged += (_, _) => externalChanges++;

        // This persists directly to settings.Save() but marks a store self-write, so the store must
        // suppress Changed and the view model must not treat it as an external change.
        vm.AutoStart = !vm.AutoStart;

        Assert.Equal(0, externalChanges);

        // Control: a genuine external save (no self-write scope) still reloads.
        settings.NotifyStock = !settings.NotifyStock;
        settings.Save();
        Assert.Equal(1, externalChanges);
    }

    [Fact]
    public void NotificationSound_LegacyOrOddValue_NormalizesToKnownTag()
    {
        var vm = NewVm(out var settings, out _, out _, out var temp);
        using (temp)
        {
            settings.NotificationSound = "subtle"; // lower-case legacy value
            vm.Activate(null);
            Assert.Equal("Subtle", vm.NotificationSound);

            settings.NotificationSound = "bogus";
            settings.Save(); // external change -> reload
            Assert.Equal("Default", vm.NotificationSound); // unknown -> default, never blank
        }
    }

    [Fact]
    public void ExternalChange_RaisesExternalChanged_ForViewOwnedRefresh()
    {
        var vm = NewVm(out var settings, out _, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);
            var externalChanges = 0;
            vm.ExternalChanged += (_, _) => externalChanges++;

            settings.NotifyStock = !settings.NotifyStock;
            settings.Save();

            Assert.Equal(1, externalChanges);
        }
    }

    [Fact]
    public void ShowChatToolCalls_Persists_AndNotifies()
    {
        var vm = NewVm(out var settings, out var appCommands, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);

            var target = !vm.ShowChatToolCalls;
            vm.ShowChatToolCalls = target;

            Assert.Equal(target, settings.ShowChatToolCalls);
            Assert.Equal(1, appCommands.NotifySettingsSavedCount);
        }
    }

    [Fact]
    public void ShowChatThinking_Persists_AndNotifies()
    {
        var vm = NewVm(out var settings, out var appCommands, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);

            Assert.True(vm.ShowChatThinking);
            vm.ShowChatThinking = false;

            Assert.False(settings.ShowChatThinking);
            Assert.False(settings.CapturePresentationSnapshot().ShowChatThinking);
            Assert.Equal(1, appCommands.NotifySettingsSavedCount);
        }
    }

    [Fact]
    public void ChatLinkPreferences_DefaultOff_AndPersistIndependently()
    {
        var vm = NewVm(out var settings, out var appCommands, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);

            Assert.False(vm.OpenChatLinksExternally);
            Assert.False(vm.ShowChatLinkPreviews);

            vm.OpenChatLinksExternally = true;
            vm.ShowChatLinkPreviews = true;

            var snapshot = settings.CapturePresentationSnapshot();
            Assert.True(snapshot.OpenChatLinksExternally);
            Assert.True(snapshot.ShowChatLinkPreviews);
            Assert.Equal(2, appCommands.NotifySettingsSavedCount);
        }
    }

    [Fact]
    public void ExternalChange_ReloadsWithoutRePersisting()
    {
        var vm = NewVm(out var settings, out var appCommands, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);
            var target = !vm.NotifyStock;

            // Simulate another surface saving a change.
            settings.NotifyStock = target;
            settings.Save();

            Assert.Equal(target, vm.NotifyStock);                  // VM reflected the external change
            Assert.Equal(0, appCommands.NotifySettingsSavedCount); // and did NOT re-persist (no echo/save-storm)
        }
    }

    [Fact]
    public void SelfChange_DoesNotDoublePersist()
    {
        var vm = NewVm(out _, out var appCommands, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);

            vm.ShowNotifications = !vm.ShowNotifications;

            Assert.Equal(1, appCommands.NotifySettingsSavedCount); // exactly one, not two
        }
    }

    [Fact]
    public void AfterDeactivate_ExternalChangeIsIgnored()
    {
        var vm = NewVm(out var settings, out _, out _, out var temp);
        using (temp)
        {
            vm.Activate(null);
            var before = vm.NotifyStock;
            vm.Deactivate();

            settings.NotifyStock = !before;
            settings.Save();

            Assert.Equal(before, vm.NotifyStock); // unsubscribed, so no reload
        }
    }
}
