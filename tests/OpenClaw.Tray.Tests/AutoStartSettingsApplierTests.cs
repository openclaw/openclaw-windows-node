using OpenClaw.Tray.Tests.Presentation;
using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public sealed class AutoStartSettingsApplierTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("locked")]
    [InlineData("unsaved-off")]
    public async Task RetryRemoval_RequiresReadableCommittedOff(string scenario)
    {
        using var temp = new TempDir();
        var file = Path.Combine(temp.Path, "settings.json");
        if (scenario == "invalid") File.WriteAllText(file, "{");
        var settings = new SettingsManager(temp.Path);
        if (scenario == "unsaved-off") settings.SaveOrThrow();
        settings.AutoStart = false;
        if (scenario == "locked") settings.SaveOrThrow();
        var before = File.Exists(file) ? File.ReadAllBytes(file) : null;
        using var gate = new SemaphoreSlim(1, 1);
        var calls = 0;
        using (scenario == "locked" ? File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            Assert.False(await AutoStartSettingsApplier.RetryRemovalAsync(gate, settings.ReadAutoStartForRetry,
                _ => { calls++; return Task.CompletedTask; }));
        }
        Assert.Equal(0, calls);
        Assert.False(settings.HasPersistenceConflict);
        Assert.Equal(before, File.Exists(file) ? File.ReadAllBytes(file) : null);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task PersistenceConflict_LeavesThePreviousPreferenceAndDoesNotApplyWindows()
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = true };
        settings.SaveOrThrow();
        using var store = new SettingsStore(settings, dispatcher);
        var other = new SettingsManager(temp.Path) { NotifyBuild = !settings.NotifyBuild };
        other.SaveOrThrow();
        var applied = false;
        var result = await AutoStartSettingsApplier.ApplyToggleAsync(false, () => settings.AutoStart,
            enabled => store.Update(null, edit => edit.AutoStart = enabled),
            _ => { applied = true; return Task.CompletedTask; }, _ => Task.FromResult(false));

        Assert.False(result);
        Assert.False(applied);
        Assert.True(store.Current.AutoStart);
        Assert.True(new SettingsManager(temp.Path).AutoStart);
    }

    [Theory]
    [InlineData(false, false)] // Failed unpackaged removal.
    [InlineData(false, true)]  // Successful but superseded removal.
    [InlineData(true, false)]  // Failed On with an inconclusive Windows query.
    public async Task Toggle_DoesNotReplayItsRequestOverDirectSave(bool requested, bool succeeds)
    {
        using var temp = new TempDir();
        using var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { AutoStart = !requested };
        using var store = new SettingsStore(settings, dispatcher);
        var origin = store.CreateOrigin();
        using var gate = new SemaphoreSlim(1, 1);
        var removal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await gate.WaitAsync();
        Task queued;
        bool? applied = null;
        try
        {
            var toggle = AutoStartSettingsApplier.ApplyToggleAsync(requested, () => settings.AutoStart,
                enabled => store.Update(origin, edit => edit.AutoStart = enabled),
                _ => removal.Task, _ => Task.FromResult(requested));
            Assert.False(toggle.IsCompleted);
            Assert.Equal(requested, new SettingsManager(temp.Path).AutoStart);

            // app.settings.set saves directly, then queues its Windows effect.
            settings.AutoStart = !requested;
            settings.Save();
            Assert.Equal(!requested, new SettingsManager(temp.Path).AutoStart);
            queued = AutoStartSettingsApplier.ApplyLatestAsync(gate, () => settings.AutoStart,
                enabled => { applied = enabled; return Task.CompletedTask; });
            Assert.False(queued.IsCompleted);
            if (succeeds) removal.SetResult();
            else removal.SetException(new IOException("Windows change failed"));
            Assert.False(await toggle);
        }
        finally { gate.Release(); }

        await queued;
        Assert.Equal(!requested, applied);
        Assert.Equal(!requested, new SettingsManager(temp.Path).AutoStart);
        Assert.Equal(2, store.Current.Version);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_DoesNotOverwriteAChangedPreferenceWhileQueryingWindows(bool firstSaveFails)
    {
        var preference = false;
        var recovery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var toggle = AutoStartSettingsApplier.ApplyToggleAsync(true, () => preference,
            enabled =>
            {
                if (++writes == 1 && firstSaveFails) throw new IOException("Save failed");
                preference = enabled;
            },
            _ => throw new IOException("Windows unavailable"), _ => recovery.Task);
        Assert.False(toggle.IsCompleted);
        var newer = !preference;
        preference = newer;
        recovery.SetResult(!newer);
        Assert.False(await toggle);
        Assert.Equal(newer, preference);
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData(false, true, false)] // No committed Off to keep.
    [InlineData(false, false, true)]  // Packaged Windows state remains authoritative.
    [InlineData(true, false, false)] // Failed unpackaged On.
    public async Task FailedToggle_StillPersistsRequiredRecovery(
        bool requested, bool firstSaveFails, bool recovered)
    {
        var writes = new List<bool>();
        var applied = false;
        var preference = !requested;
        var result = await AutoStartSettingsApplier.ApplyToggleAsync(requested, () => preference,
            value =>
            {
                writes.Add(value);
                if (firstSaveFails && writes.Count == 1) throw new IOException("Save failed");
                preference = value;
            },
            _ => { applied = true; throw new InvalidOperationException("Windows refused"); },
            _ => Task.FromResult(recovered));

        Assert.False(result);
        Assert.Equal(!firstSaveFails, applied);
        Assert.Equal([requested, recovered], writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyLatestAsync_QueuedSave_ReadsPreferenceAfterGateAcquisition(bool initial)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var preference = initial;
        var reads = 0;
        var writes = new List<bool>();

        await gate.WaitAsync();
        var pending = AutoStartSettingsApplier.ApplyLatestAsync(
            gate,
            () =>
            {
                reads++;
                return preference;
            },
            enabled =>
            {
                writes.Add(enabled);
                return Task.CompletedTask;
            });
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, reads);
            Assert.Empty(writes);
            preference = !initial;
        }
        finally
        {
            gate.Release();
        }

        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, reads);
        Assert.Equal(new[] { !initial }, writes);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task ApplyLatestAsync_HoldsGateUntilWindowsWriteCompletes()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<bool>();
        var preference = true;
        var secondRead = false;

        var first = AutoStartSettingsApplier.ApplyLatestAsync(
            gate,
            () => preference,
            async enabled =>
            {
                await releaseFirstWrite.Task;
                writes.Add(enabled);
            });

        preference = false;
        var second = AutoStartSettingsApplier.ApplyLatestAsync(
            gate,
            () =>
            {
                secondRead = true;
                return preference;
            },
            enabled =>
            {
                writes.Add(enabled);
                return Task.CompletedTask;
            });
        try
        {
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(secondRead);
            Assert.Empty(writes);
        }
        finally
        {
            releaseFirstWrite.SetResult();
        }

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { true, false }, writes);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyLatestAsync_FailureIsPropagatedAndReleasesGate(bool readFails)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var failure = new InvalidOperationException("injected auto-start failure");
        var failing = AutoStartSettingsApplier.ApplyLatestAsync(
            gate,
            () => readFails ? throw failure : true,
            _ => Task.FromException(failure));

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => failing.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(failure, actual);
        Assert.Equal(1, gate.CurrentCount);

        bool? applied = null;
        await AutoStartSettingsApplier.ApplyLatestAsync(
            gate,
            () => false,
            enabled =>
            {
                applied = enabled;
                return Task.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(false, applied);
        Assert.Equal(1, gate.CurrentCount);
    }
}
