using OpenClaw.Shared;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// A check that finds the update prompt or install already running must not
/// replace the known update with a busy failure (#1960 triage).
/// </summary>
public sealed class UpdateBusyStatusPolicyTests
{
    private static readonly DateTime CheckedAt = new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("prompted")]
    [InlineData("download requested")]
    public void ManualCheckWhileThePromptOrInstallRuns_KeepsTheAvailableUpdate(string detail)
    {
        var prompted = new UpdateCommandCenterInfo
        {
            Status = UpdateCommandCenterInfo.AvailableStatus,
            CurrentVersion = "2026.12.1",
            LatestVersion = "v2026.12.4-alpha.1",
            CheckedAt = CheckedAt.AddMinutes(-2),
            Detail = detail
        };

        var afterBusyCheck = UpdateBusyStatusPolicy.ForBusyCheck(prompted, "2026.12.1", CheckedAt);

        // Remind Later writes no status, so this is also what stays visible after it.
        Assert.Same(prompted, afterBusyCheck);
        Assert.Equal(UpdateCommandCenterInfo.AvailableStatus, afterBusyCheck.Status);
        Assert.True(afterBusyCheck.IsUpdateAvailable);
        Assert.Equal("v2026.12.4-alpha.1", afterBusyCheck.LatestVersion);
    }

    [Fact]
    public void BusyCheckWithoutAKnownUpdate_ReportsTheBusyFailure()
    {
        foreach (var current in new UpdateCommandCenterInfo?[]
                 {
                     null,
                     new() { Status = "Not checked", CurrentVersion = "2026.12.1" },
                     new() { Status = "Failed", CurrentVersion = "2026.12.1", Detail = "download or install failed" },
                 })
        {
            var info = UpdateBusyStatusPolicy.ForBusyCheck(current, "2026.12.1", CheckedAt);

            Assert.Equal("Failed", info.Status);
            Assert.Equal(UpdateBusyStatusPolicy.BusyDetail, info.Detail);
            Assert.Equal("2026.12.1", info.CurrentVersion);
            Assert.Equal(CheckedAt, info.CheckedAt);
        }
    }

    [Fact]
    public void Coordinator_RoutesBothBusyPathsThroughThePolicy()
    {
        // WinUI-only seam: UpdateCoordinator cannot run in this test host. Retire this
        // guard when the coordinator's check flow gets a host-independent test seam.
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Services", "UpdateCoordinator.cs"));

        Assert.Equal(2, CountOccurrences(source, "UpdateBusyStatusPolicy.ForBusyCheck("));
        Assert.DoesNotContain(UpdateBusyStatusPolicy.BusyDetail, source);
    }

    [Fact]
    public void Coordinator_ReservesThePromptBeforeReleasingTheCheckGate()
    {
        // WinUI-only seam, as above. The coordinator is the only admission owner for the
        // release updater: the prompt must be reserved while the check gate is held, so a
        // check that takes the gate next sees the reservation instead of racing the prompt.
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Services", "UpdateCoordinator.cs"));
        const string reservation = "Interlocked.CompareExchange(ref _updateInstallInProgress, 1, 0)";
        const string stageTwo = "// === Stage 2:";

        Assert.Equal(1, CountOccurrences(source, reservation));
        var reserve = source.IndexOf(reservation, StringComparison.Ordinal);
        var stage2 = source.IndexOf(stageTwo, StringComparison.Ordinal);
        Assert.True(stage2 > 0, "Stage 2 marker not found");
        var lastGateRelease = source.LastIndexOf(
            "_updateCheckGate.Release();", stage2, StringComparison.Ordinal);
        Assert.True(reserve < lastGateRelease,
            "The prompt must be reserved before the check gate is released.");

        // The first busy check must come before the updater is loaded or checked, so a
        // check during the prompt never touches the updater.
        var busyRead = source.IndexOf(
            "Volatile.Read(ref _updateInstallInProgress)", StringComparison.Ordinal);
        Assert.True(busyRead > 0, "Busy check not found");
        Assert.True(busyRead < source.IndexOf("_updaterLoader.Load()", StringComparison.Ordinal),
            "The busy check must come before the updater is loaded.");
        Assert.True(busyRead < source.IndexOf("UpdateCheckPipeline.CheckAsync(", StringComparison.Ordinal),
            "The busy check must come before the update check.");

        var loader = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Services", "UpdateBackendLoader.cs"));
        Assert.DoesNotContain("SemaphoreSlim", loader);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
