using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Connection;
using OpenClaw.TestSupport;
using OpenClawTray.Services;
using Xunit;

namespace OpenClaw.Tray.Tests;

public sealed class WslGatewayKeepAliveServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly WindowsSessionEndingSignal _session = new();
    private readonly List<CancellationToken> _listCalls = [];
    private readonly TaskCompletionSource _listingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string[]> _starts = [];
    private readonly WslGatewayKeepAliveService _service;
    private Action? _duringPreparation;
    private Action? _duringInspection;
    private readonly TaskCompletionSource<IReadOnlyList<WslDistroInfo>> _listing =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WslGatewayKeepAliveServiceTests()
    {
        var registry = new GatewayRegistry(_temp.Path);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "local", Url = "ws://localhost:18789", IsLocal = true, SetupManagedDistroName = "Synthetic"
        });
        registry.SetActive("local");
        var settings = new SettingsManager(_temp.Path);
        _service = new(() => settings, () => { _duringPreparation?.Invoke(); return registry; }, _session,
            token => { _listCalls.Add(token); _listingStarted.TrySetResult(); return _listing.Task; },
            (_, _) => { _duringInspection?.Invoke(); return false; },
            psi => { _starts.Add([.. psi.ArgumentList]); return null; });
    }

    public void Dispose() => _temp.Dispose();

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
    public async Task VetoDuringInspectionAllowsFreshRepairButNotTheInterruptedAttempt()
    {
        CompleteListing();
        _duringInspection = () =>
        {
            _session.ObserveWindowMessage(0x0011, false);
            _session.ObserveWindowMessage(0x0016, false);
        };
        using var repair = new CancellationTokenSource();
        await _service.TryEnsureAsync(repair.Token);
        Assert.Empty(_starts);
        _duringInspection = null;
        await _service.TryEnsureAsync(repair.Token);
        Assert.Single(_starts);
    }
}
