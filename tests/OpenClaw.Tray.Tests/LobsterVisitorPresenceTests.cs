using OpenClawTray.Chat.LobsterVisits;
using static OpenClaw.Tray.Tests.LobsterVisitOwnerTests;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// The composer visitor while full Settings hides its retained composer, driven through the real
/// <see cref="LobsterVisitOwner"/>. Seed 42 follows the upstream "firstVisitActs" and "scheduleTwoHours" traces:
/// it arrives at 5675 ms, first acts at 11152 ms, leaves at 166834 ms and returns at 2611774 ms.
/// </summary>
public sealed class LobsterVisitorPresenceTests
{
    private static readonly DateTime Start = new(2026, 7, 15, 12, 0, 0);
    private static readonly LobsterScene Hub = new(new LobsterLane(296, 649, 0), null, null);

    [Fact]
    public void HiddenSurface_HoldsAnArrivalUntilTheComposerShowsAgain()
    {
        var visit = new Visit();
        visit.Clock.Advance(5000);

        visit.Presence.SetSurfaceVisible(false);
        visit.Clock.Advance(3_600_000);

        Assert.Equal(0, visit.Journal.Arrivals);
        Assert.Equal(LobsterPresence.Out, visit.Snapshot.Presence);

        visit.Presence.SetSurfaceVisible(true);
        visit.Clock.Advance(600);
        Assert.Equal(LobsterPresence.Out, visit.Snapshot.Presence);
        visit.Clock.Advance(200);

        Assert.Equal(LobsterPresence.In, visit.Snapshot.Presence);
        Assert.Equal(1, visit.Journal.Arrivals);
    }

    [Fact]
    public void HiddenSurface_PausesAPresentVisitorAndResumesWithTheTimeItHadLeft()
    {
        var visit = new Visit();
        visit.Clock.Advance(8000);
        var facing = visit.Snapshot.Facing;
        visit.Owner.HandleHoldStart();

        visit.Presence.SetSurfaceVisible(false);
        visit.Acts.Clear();
        visit.Presence.HandlePointerMoved(PointerAway(facing), 100);
        visit.Clock.Advance(3_600_000);

        Assert.Equal(facing, visit.Snapshot.Facing);
        Assert.Equal(LobsterPresence.In, visit.Snapshot.Presence);
        Assert.Equal(1, visit.Journal.Arrivals);
        Assert.DoesNotContain(visit.Acts, act => act is not null);

        visit.Presence.SetSurfaceVisible(true);
        visit.Presence.HandlePointerMoved(PointerAway(facing), 100);
        Assert.Equal(-facing, visit.Snapshot.Facing);
        visit.Clock.Advance(30_000);

        Assert.Contains(visit.Acts, act => act is not null);
        Assert.DoesNotContain(visit.Acts, act => act == LobsterAct.Pet);

        // 8000 + 30000 ms of visit time so far; the stay still ends at 166834 ms.
        visit.Clock.Advance(166_000 - 38_000);
        Assert.Equal(LobsterPresence.In, visit.Snapshot.Presence);
        visit.Clock.Advance(1500);
        Assert.Equal(LobsterPresence.Out, visit.Snapshot.Presence);
        Assert.Equal(1, visit.Journal.Arrivals);
    }

    [Fact]
    public void HighContrastEndingWhileTheSurfaceIsHidden_KeepsTheVisitUnseenUntilTheComposerShows()
    {
        var visit = new Visit();
        visit.Presence.SetHighContrast(true);
        visit.Clock.Advance(8000);
        Assert.Equal(1, visit.Journal.Arrivals);

        visit.Presence.SetSurfaceVisible(false);
        visit.Presence.SetHighContrast(false);
        visit.Acts.Clear();
        var facing = visit.Snapshot.Facing;
        visit.Presence.HandlePointerMoved(PointerAway(facing), 100);
        visit.Clock.Advance(3_600_000);

        Assert.False(visit.Presence.IsShown);
        Assert.Equal(facing, visit.Snapshot.Facing);
        Assert.Equal(LobsterPresence.In, visit.Snapshot.Presence);
        Assert.DoesNotContain(visit.Acts, act => act is not null);

        visit.Presence.SetSurfaceVisible(true);
        visit.Clock.Advance(30_000);

        Assert.True(visit.Presence.IsShown);
        Assert.Contains(visit.Acts, act => act is not null);
    }

    [Fact]
    public void MinimizedWindow_KeepsUpstreamHiddenTabSemantics()
    {
        var visit = new Visit();
        visit.Clock.Advance(5000);

        visit.Presence.SetWindowVisible(false);
        visit.Clock.Advance(30_000);

        Assert.Equal(1, visit.Journal.Arrivals);
        Assert.Equal(LobsterPresence.In, visit.Snapshot.Presence);
        Assert.DoesNotContain(visit.Acts, act => act is not null);

        visit.Presence.SetWindowVisible(true);
        visit.Clock.Advance(30_000);

        Assert.Contains(visit.Acts, act => act is not null);
    }

    private static double PointerAway(int facing) => facing == 1 ? 0 : 200;

    private sealed class Visit
    {
        internal Visit()
        {
            Presence = new LobsterVisitorPresence(Clock);
            Owner = new LobsterVisitOwner(Presence, Journal);
            Owner.UpdateScene(Hub);
            Owner.Changed += () => Acts.Add(Owner.Snapshot()!.Act);
            Presence.Attach(Owner);
            Owner.Connect(new LobsterVisitInputs(42, LobsterVisitMode.Idle));
        }

        internal FakeScheduler Clock { get; } = new(Start);
        internal FakeJournal Journal { get; } = new(new LobsterFamiliarity(0, 0));
        internal LobsterVisitorPresence Presence { get; }
        internal LobsterVisitOwner Owner { get; }
        internal List<LobsterAct?> Acts { get; } = [];
        internal LobsterVisitSnapshot Snapshot => Owner.Snapshot()!;
    }
}
