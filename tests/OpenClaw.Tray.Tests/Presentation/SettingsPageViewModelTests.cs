using OpenClaw.Shared;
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
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task AutoStart_RefusedOffRefreshesOnceEvenAfterPageDisposal(
        bool taskSurvives, bool permanent, bool leavePage)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = true };
        using var store = new SettingsStore(settings, dispatcher);
        using var gate = new SemaphoreSlim(1, 1);
        var task = taskSurvives ? StartupTaskInspection.ExpectedEnabled : StartupTaskInspection.Absent;
        var run = taskSurvives ? 2 : 0;
        var attempts = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Remove(bool enabled)
        {
            Assert.False(enabled);
            if (++attempts == 1 && leavePage)
                await release.Task;
            if (attempts == 2 && !permanent)
            {
                task = StartupTaskInspection.Absent;
                run = 2;
            }
            AutoStartSettingsApplier.DisableUnpackaged(() => { }, () => task, () => run, temp.Path, "Temporary");
        }

        Task? toggle = null;
        Task? refresh = null;
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(
                SetupStartupPolicy.ReadUnpackagedRegistration(() => task, () => run) is not false),
        };
        commands.ApplyToggle = (origin, value) =>
        {
            var pending = AutoStartSettingsApplier.ApplyToggleAsync(value, () => settings.AutoStart,
                enabled => store.Update(origin, edit => edit.AutoStart = enabled), Remove, _ => Task.FromResult(false),
                commands.NotifySettingsSaved);
            toggle = pending;
            return pending;
        };
        commands.SettingsChanged += (_, _) =>
            refresh = AutoStartSettingsApplier.ApplyLatestAsync(gate, () => settings.AutoStart, Remove);
        using var vm = new SettingsPageViewModel(store, commands);
        vm.Activate(null);
        var saved = 0;
        vm.SavedIndicated += (_, _) => saved++;
        vm.AutoStart = false;
        Assert.NotNull(toggle);
        if (leavePage)
        {
            Assert.Equal(1, attempts);
            Assert.False(toggle.IsCompleted);
            vm.Dispose();
            release.SetResult();
        }
        await toggle;

        Assert.Equal(2, attempts);
        Assert.NotNull(refresh);
        if (permanent) await Assert.ThrowsAsync<AutoStartRefusedException>(() => refresh);
        else await refresh;
        Assert.Equal(permanent, task != StartupTaskInspection.Absent || run == 0);
        Assert.Equal(permanent, vm.AutoStartRemovalFailed);
        Assert.False(vm.AutoStart);
        Assert.False(new SettingsManager(temp.Path).AutoStart);
        Assert.Equal(1, store.Current.Version);
        Assert.Equal(0, saved);
    }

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
        var writes = 0;
        var commands = new SelfWritingAppCommands(store)
        {
            CheckAutoStartRemovalPending = () => Task.FromResult(++checks == 1 || stillRegistered),
            ApplyToggle = (origin, requested) => AutoStartSettingsApplier.ApplyToggleAsync(
                requested, () => settings.AutoStart,
                enabled => store.Update(origin, edit => edit.AutoStart = enabled),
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
        Assert.True(settings.HasPersistenceConflict);
        Assert.False(new SettingsManager(temp.Path).AutoStart);
        Assert.False(vm.AutoStart);
        Assert.Equal(0, writes);
        Assert.Equal(0, saved);
        Assert.Equal(2, checks);
        Assert.Equal(stillRegistered, vm.AutoStartRemovalFailed);
    }

    [Fact]
    public void AutoStart_UnconfirmedOffWarnsWithoutFlashingSavedOnReopen()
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
        Assert.Equal(1, store.Current.Version);
        Assert.Equal(0, saved);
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
