using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Connection;
using OpenClaw.TestSupport;
using OpenClawTray.Services;
using Xunit;

namespace OpenClaw.Tray.Tests;

[Collection(OpenClawTrayDataDirEnvironmentCollection.Name)]
public sealed class WslGatewayKeepAliveServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly EnvironmentScope _environment = new();
    private readonly GatewayRegistry _registry;
    private readonly List<int> _lookups = [];
    private readonly List<int> _stopped = [];
    private bool _scanned;
    private readonly WindowsSessionEndingSignal _session = new();
    private readonly List<CancellationToken> _listCalls = [];
    private readonly TaskCompletionSource _listingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string[]> _starts = [];
    private readonly WslGatewayKeepAliveService _service;
    private Action? _duringPreparation;
    private Action? _betweenProcesses;
    private Action? _afterScan;
    private Action? _duringMarkerCheck;
    private Func<int, string?>? _lookup;
    private readonly TaskCompletionSource<IReadOnlyList<WslDistroInfo>> _listing =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WslGatewayKeepAliveServiceTests()
    {
        _environment.Set("OPENCLAW_TRAY_LOCALAPPDATA_DIR", _temp.Path);
        _registry = new GatewayRegistry(_temp.Path);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "local", Url = "ws://localhost:18789", IsLocal = true, SetupManagedDistroName = "Synthetic"
        });
        _registry.SetActive("local");
        var settings = new SettingsManager(_temp.Path);
        _service = new(() => settings, () => { _duringPreparation?.Invoke(); return _registry; }, _session,
            token => { _listCalls.Add(token); _listingStarted.TrySetResult(); return _listing.Task; },
            EnumerateProcesses,
            pid => { _lookups.Add(pid); return _lookup?.Invoke(pid); },
            (pid, _) => { _duringMarkerCheck?.Invoke(); return pid == 33; },
            psi => { _starts.Add([.. psi.ArgumentList]); return null; });
    }

    private IEnumerable<(int Id, Action Stop)> EnumerateProcesses()
    {
        _scanned = true;
        yield return (11, () => _stopped.Add(11));
        _betweenProcesses?.Invoke();
        yield return (22, () => _stopped.Add(22));
        _afterScan?.Invoke();
    }

    public void Dispose()
    {
        _environment.Dispose();
        _temp.Dispose();
    }

    private void CompleteListing() => _listing.SetResult([new("Synthetic", "Running", 2)]);

    [Fact]
    public async Task EndingBlocksStartupAndRepairUntilWindowsCancels()
    {
        CompleteListing();
        _session.ObserveWindowMessage(0x0011, false);
        await _service.TryEnsureAsync();
        await _service.TryEnsureAsync(CancellationToken.None);
        Assert.Empty(_listCalls);
        Assert.Empty(_starts);

        _session.ObserveWindowMessage(0x0016, false);
        await _service.TryEnsureAsync();
        Assert.Equal(["-d", "Synthetic", "--", "sleep", "infinity"], Assert.Single(_starts));
    }

    [Fact]
    public async Task SessionEndDuringPreparationPreventsListing()
    {
        CompleteListing();
        _duringPreparation = () => _session.ObserveWindowMessage(0x0011, false);
        await _service.TryEnsureAsync();
        Assert.Empty(_listCalls);
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task CancelledRepairDoesNotEvenListDistros()
    {
        CompleteListing();
        await _service.TryEnsureAsync(new CancellationToken(canceled: true));
        Assert.Empty(_listCalls);
        Assert.Empty(_starts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDuringListingPreventsStartEvenIfListingSucceeds(bool startup)
    {
        using var repair = new CancellationTokenSource();
        var pending = startup ? _service.TryEnsureAsync() : _service.TryEnsureAsync(repair.Token);
        await Task.WhenAny(pending, _listingStarted.Task);
        Assert.Single(_listCalls);
        if (startup)
            _session.ObserveWindowMessage(0x0011, false);
        else
            repair.Cancel();
        CompleteListing();
        await pending;
        Assert.Empty(_starts);
        Assert.Equal(startup ? CancellationToken.None : repair.Token, Assert.Single(_listCalls));
    }

    [Fact]
    public async Task SignOutDuringMarkerCheckSkipsLookupAndDoesNotFallBackToScan()
    {
        CompleteListing();
        var marker = MarkerPath("Synthetic");
        File.WriteAllText(marker, """{"DistroName":"Synthetic","Pid":33,"StartTimeUtc":"2026-12-16T12:00:00Z"}""");
        _duringMarkerCheck = () => _session.ObserveWindowMessage(0x0011, false);
        await _service.TryEnsureAsync();
        Assert.False(_scanned);
        Assert.Empty(_lookups);
        Assert.Empty(_starts);
        Assert.True(File.Exists(marker));

        _session.ObserveWindowMessage(0x0016, false);
        _duringMarkerCheck = null;
        _lookup = _ => "wsl.exe -d Synthetic -- sleep infinity";
        await _service.TryEnsureAsync();
        Assert.Equal([33], _lookups);
        Assert.False(_scanned);
        Assert.Empty(_starts);
    }

    [Fact]
    public async Task VetoDuringInspectionAllowsFreshRepairButNotTheInterruptedAttempt()
    {
        CompleteListing();
        _lookup = _ =>
        {
            _session.ObserveWindowMessage(0x0011, false);
            _session.ObserveWindowMessage(0x0016, false);
            return null;
        };
        using var repair = new CancellationTokenSource();
        await _service.TryEnsureAsync(repair.Token);
        Assert.Empty(_starts);
        Assert.Equal([11], _lookups);
        _lookup = null;
        await _service.TryEnsureAsync(repair.Token);
        Assert.Equal([11, 11, 22], _lookups);
        Assert.Single(_starts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepairCancelledBetweenProcessesSkipsNextLookupAndAnyMutation(bool cleanup)
    {
        var marker = cleanup ? PrepareStaleMarker() : null;
        CompleteListing();
        using var repair = new CancellationTokenSource();
        _betweenProcesses = repair.Cancel;
        await _service.TryEnsureAsync(repair.Token);
        Assert.Equal([11], _lookups);
        Assert.Empty(_starts);
        Assert.Empty(_stopped);
        if (cleanup) Assert.True(File.Exists(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptionAfterScanBlocksOnlyTheCurrentLaunch(bool startup)
    {
        CompleteListing();
        using var repair = new CancellationTokenSource();
        _afterScan = startup ? () => _session.ObserveWindowMessage(0x0011, false) : repair.Cancel;

        if (startup)
            await _service.TryEnsureAsync();
        else
            await _service.TryEnsureAsync(repair.Token);

        Assert.Equal([11, 22], _lookups);
        Assert.Empty(_starts);

        _afterScan = null;
        if (startup)
        {
            _session.ObserveWindowMessage(0x0016, false);
            await _service.TryEnsureAsync();
        }
        else
        {
            using var freshRepair = new CancellationTokenSource();
            await _service.TryEnsureAsync(freshRepair.Token);
        }
        Assert.Equal(["-d", "Synthetic", "--", "sleep", "infinity"], Assert.Single(_starts));
    }

    [Fact]
    public async Task CancellationAfterLastLookupPreservesStaleMarker()
    {
        var marker = PrepareStaleMarker();
        CompleteListing();
        using var repair = new CancellationTokenSource();
        _afterScan = repair.Cancel;
        await _service.TryEnsureAsync(repair.Token);
        Assert.Equal([11, 22], _lookups);
        Assert.True(File.Exists(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedCleanupPreservesProcessAndMarkerUntilFreshAttempt(bool signOut)
    {
        var marker = PrepareStaleMarker();
        CompleteListing();
        using var repair = new CancellationTokenSource();
        const string matching = "wsl.exe -d Stale -- sleep infinity";
        _lookup = _ =>
        {
            if (signOut)
                _session.ObserveWindowMessage(0x0011, false);
            else
                repair.Cancel();
            return matching;
        };
        await _service.TryEnsureAsync(repair.Token);
        Assert.Equal([11], _lookups);
        Assert.Empty(_stopped);
        Assert.True(File.Exists(marker));

        if (signOut)
            _session.ObserveWindowMessage(0x0016, false);
        _lookup = pid => pid == 22 ? matching : null;
        await _service.TryEnsureAsync();
        Assert.Equal([11, 11, 22], _lookups);
        Assert.Equal([22], _stopped);
        Assert.False(File.Exists(marker));
    }

    private string PrepareStaleMarker()
    {
        // Retain explicit management for isolated profile admission, but target a native gateway.
        _registry.AddOrUpdate(_registry.GetActive()! with { NativePackageFamilyName = "Synthetic.Native" });
        var marker = MarkerPath("Stale");
        File.WriteAllText(marker, """{"DistroName":"Stale"}""");
        return marker;
    }

    private static string MarkerPath(string distro)
    {
        var dir = Directory.CreateDirectory(Path.Combine(
            SetupExistingGatewayClassifier.ResolveLocalDataPath(), "wsl-keepalive"));
        return Path.Combine(dir.FullName, $"{distro}.json");
    }
}
