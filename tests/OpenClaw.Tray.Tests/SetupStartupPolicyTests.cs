using System.Text.RegularExpressions;
using OpenClawTray.Services;
using OpenClaw.Shared;

namespace OpenClaw.Tray.Tests;

public sealed class SetupStartupPolicyTests
{
    [Theory]
    [InlineData(StartupTaskInspection.Absent, true, false)]
    [InlineData(StartupTaskInspection.ExpectedEnabled, false, false)]
    [InlineData(StartupTaskInspection.Different, false, true)]
    [InlineData(StartupTaskInspection.Unknown, false, true)]
    public void ConfirmedRejectionStillRequiresExactTaskInspection(
        StartupTaskInspection inspection, bool fallback, bool rejects)
    {
        var writes = 0;
        var removals = 0;
        void Apply() => SetupStartupPolicy.ApplyUnpackaged(true,
            () => StartupTaskRegistrationOutcome.Rejected, () => inspection,
            () => throw new InvalidOperationException("Must not delete another task"),
            () => writes++, () => removals++);
        if (rejects) Assert.Throws<InvalidOperationException>(Apply);
        else Apply();
        Assert.Equal(fallback ? 1 : 0, writes);
        Assert.Equal(inspection == StartupTaskInspection.ExpectedEnabled ? 1 : 0, removals);
    }

    [Theory]
    [InlineData(StartupTaskInspection.Different, null, true, true)]
    [InlineData(StartupTaskInspection.Different, null, false, false)]
    [InlineData(StartupTaskInspection.ExpectedEnabled, true, true, true)]
    [InlineData(StartupTaskInspection.ExpectedEnabled, true, false, true)]
    [InlineData(StartupTaskInspection.Absent, false, false, false)]
    [InlineData(StartupTaskInspection.Unknown, null, false, false)] // No answer: the Off request stands.
    [InlineData(null, null, false, false)] // The query threw.
    [InlineData(StartupTaskInspection.Unknown, null, true, true)] // A failed On keeps On.
    public void FailedChange_OnlyAConfirmedTaskOverridesTheRequest(
        StartupTaskInspection? inspection, bool? registered, bool requested, bool stored)
    {
        Assert.Equal(registered, SetupStartupPolicy.TaskRegistration(inspection));
        Assert.Equal(stored, SetupStartupPolicy.ResolveUnpackagedAfterFailedChange(
            requested, () => SetupStartupPolicy.TaskRegistration(inspection), () => false));
    }

    [Theory]
    [InlineData(0, true, true)] // Value present.
    [InlineData(2, false, false)] // ERROR_FILE_NOT_FOUND: value or Run key missing.
    [InlineData(3, false, false)] // ERROR_PATH_NOT_FOUND.
    [InlineData(5, null, false)] // ERROR_ACCESS_DENIED is no answer, not absence.
    [InlineData(1018, null, false)] // ERROR_KEY_DELETED: .NET GetValue returns null here.
    public void FailedOff_OnlyAConfirmedRunValueStaysOn(int queryStatus, bool? registered, bool stored)
    {
        Assert.Equal(registered, SetupStartupPolicy.RunValueRegistration(queryStatus));
        Assert.Equal(stored, SetupStartupPolicy.ResolveUnpackagedAfterFailedChange(
            false, () => SetupStartupPolicy.RunValueRegistration(queryStatus), () => false));
    }

    [Theory]
    [InlineData(StartupTaskInspection.Absent)]
    [InlineData(StartupTaskInspection.Different)]
    [InlineData(StartupTaskInspection.Unknown)]
    public void AmbiguousRegistrationNeverCreatesRunKey(StartupTaskInspection inspection)
    {
        var writes = 0;
        Assert.Throws<InvalidOperationException>(() => SetupStartupPolicy.ApplyUnpackaged(true,
            () => StartupTaskRegistrationOutcome.Unknown, () => inspection, () => true,
            () => writes++, () => { }));
        Assert.Equal(0, writes);
    }

    [Fact]
    public void AmbiguousRegistrationCanCompleteOnlyWithExactEnabledTaskProof()
    {
        var removedRunKey = false;
        SetupStartupPolicy.ApplyUnpackaged(true, () => StartupTaskRegistrationOutcome.Unknown,
            () => StartupTaskInspection.ExpectedEnabled, () => true,
            () => throw new Exception("Must not create duplicate startup"), () => removedRunKey = true);
        Assert.True(removedRunKey);
    }

    [Fact]
    public void DisableRequiresBothRunKeyRemovalAndSuccessfulTaskRemoval()
    {
        var keyRemoved = false;
        Assert.Throws<InvalidOperationException>(() => SetupStartupPolicy.ApplyUnpackaged(false,
            () => throw new Exception(), () => StartupTaskInspection.ExpectedEnabled, () => false, () => throw new Exception(),
            () => keyRemoved = true));
        Assert.True(keyRemoved);
        var taskRemoved = false;
        SetupStartupPolicy.ApplyUnpackaged(false, () => StartupTaskRegistrationOutcome.Rejected, () => StartupTaskInspection.ExpectedEnabled,
            () => { taskRemoved = true; return true; }, () => { }, () => { });
        Assert.True(taskRemoved);
    }

    [Fact]
    public void MissingTaskIsIdempotentButUnknownTaskStateIsNotSuccess()
    {
        SetupStartupPolicy.ApplyUnpackaged(false, () => StartupTaskRegistrationOutcome.Rejected, () => StartupTaskInspection.Absent,
            () => throw new Exception("Must not remove absent task"), () => { }, () => { });
        Assert.Throws<IOException>(() => SetupStartupPolicy.ApplyUnpackaged(false, () => StartupTaskRegistrationOutcome.Rejected,
            () => throw new IOException("Cannot query"), () => true, () => { }, () => { }));
    }

    [Fact]
    public void EnableConfirmsFallbackAndDoesNotSwallowRegistryFailures()
    {
        var fallback = false;
        SetupStartupPolicy.ApplyUnpackaged(true, () => StartupTaskRegistrationOutcome.Rejected, () => StartupTaskInspection.Absent, () => true,
            () => fallback = true, () => { });
        Assert.True(fallback);
        Assert.Throws<UnauthorizedAccessException>(() => SetupStartupPolicy.ApplyUnpackaged(true,
            () => StartupTaskRegistrationOutcome.Rejected, () => StartupTaskInspection.Absent, () => true, () => throw new UnauthorizedAccessException(), () => { }));
        Assert.Throws<IOException>(() => SetupStartupPolicy.ApplyUnpackaged(true,
            () => StartupTaskRegistrationOutcome.Registered, () => StartupTaskInspection.Absent, () => true, () => { }, () => throw new IOException()));
    }

    [Fact]
    public async Task ClassicFailureIsAcknowledgedBeforeRestartCanContinue()
    {
        var calls = new List<string>();
        var warning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = SetupStartupPolicy.ApplyClassicPreferenceAsync(true,
            _ => { calls.Add("apply"); throw new InvalidOperationException("Windows permission"); },
            () => { calls.Add("startup-warning"); return warning.Task; });
        Assert.False(stage.IsCompleted);
        warning.SetResult();
        await stage;
        calls.Add("restart");
        Assert.Equal(["apply", "startup-warning", "restart"], calls);
        await SetupStartupPolicy.ApplyClassicPreferenceAsync(null,
            _ => throw new Exception("Preserve must not apply"), () => throw new Exception("Must not warn"));
    }

    [Fact]
    public async Task ExplicitSetupUsesTheExistingMutationGateAndRejectsReplacedIntent()
    {
        using var gate = new SemaphoreSlim(0, 1);
        var preference = false;
        var writes = 0;
        var task = AutoStartSettingsApplier.ApplyExplicitAsync(gate, false, () => preference,
            _ => { writes++; return Task.CompletedTask; }, CancellationToken.None);
        preference = true;
        gate.Release();
        await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        Assert.Equal(0, writes);
    }

    [Fact]
    public void EveryRunKeyWriteUsesTheSharedBackgroundLaunchCommand()
    {
        var source = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Services", "AutoStartManager.cs"));
        var writes = Regex.Matches(source, @"\.SetValue\(AppName,[^;]*;").Select(match => match.Value).ToList();

        // A Run entry without --background opens a window at logon (#1957).
        Assert.NotEmpty(writes);
        Assert.All(writes, write =>
            Assert.Contains("WindowsStartupTaskRegistration.CreateBackgroundLaunchCommand(", write));
    }
}
