using System.Runtime.InteropServices;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public sealed class StoreUpdateWorkflowTests
{
    [Fact]
    public async Task NonStoreReleaseDoesNotContactStore()
    {
        var workflow = new StoreUpdateWorkflow(error => Assert.Fail(error.ToString()));
        var result = await workflow.RunAsync(false,
            () => throw new InvalidOperationException("Store must not load"), _ => Assert.Fail(),
            CancellationToken.None);
        Assert.Equal(StoreUpdateState.Unsupported, result);
    }

    [Fact]
    public async Task EmptySuccessfulCheckDoesNotRequestInstallation()
    {
        var backend = new Backend { Available = Task.FromResult(false) };
        var states = new List<StoreUpdateState>();
        var workflow = new StoreUpdateWorkflow(error => Assert.Fail(error.ToString()));
        var result = await workflow.RunAsync(true, () => backend, states.Add, CancellationToken.None);
        Assert.Equal(StoreUpdateState.Current, result);
        Assert.Equal([StoreUpdateState.Checking], states);
        Assert.Equal(0, backend.InstallRequests);
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Canceled")]
    [InlineData("Failed")]
    [InlineData("Unknown")]
    public async Task AvailableUpdateRequestsInstallationAndPreservesStoreOutcome(string outcome)
    {
        var backend = new Backend { Installation = Task.FromResult(Enum.Parse<StoreUpdateState>(outcome)) };
        var states = new List<StoreUpdateState>();
        var workflow = new StoreUpdateWorkflow(error => Assert.Fail(error.ToString()));
        var result = await workflow.RunAsync(true, () => backend, states.Add, CancellationToken.None);
        Assert.Equal(outcome, result.ToString());
        Assert.Equal([StoreUpdateState.Checking, StoreUpdateState.Installing], states);
        Assert.Equal(1, backend.InstallRequests);
    }

    [Fact]
    public async Task FailedCheckIsNotCurrentAndNeverInstalls()
    {
        var failure = new COMException("Store unavailable");
        var errors = new List<Exception>();
        var backend = new Backend { Available = Task.FromException<bool>(failure) };
        var workflow = new StoreUpdateWorkflow(errors.Add);
        Assert.Equal(StoreUpdateState.Failed,
            await workflow.RunAsync(true, () => backend, _ => { }, CancellationToken.None));
        Assert.Equal([failure], errors);
        Assert.Equal(0, backend.InstallRequests);
    }

    [Fact]
    public async Task ExpiredCheckCannotStartAnInstallationWhenItEventuallyCompletes()
    {
        var check = new TaskCompletionSource<bool>();
        var backend = new Backend { Available = check.Task };
        using var deadline = new CancellationTokenSource();
        var workflow = new StoreUpdateWorkflow(error => Assert.Fail(error.ToString()));
        var run = workflow.RunAsync(true, () => backend, _ => { }, deadline.Token);
        deadline.Cancel();
        Assert.Equal(StoreUpdateState.Unknown, await run);
        Assert.Equal(StoreUpdateState.Busy,
            await workflow.RunAsync(true, () => backend, _ => Assert.Fail(), CancellationToken.None));
        check.SetResult(true);
        await WaitForIdleAsync(workflow);
        Assert.Equal(0, backend.InstallRequests);
    }

    [Fact]
    public async Task ExpiredInstallationKeepsNativeOperationOwnedWithoutReplay()
    {
        var install = new TaskCompletionSource<StoreUpdateState>();
        var backend = new Backend { Installation = install.Task };
        using var deadline = new CancellationTokenSource();
        var states = new List<StoreUpdateState>();
        var workflow = new StoreUpdateWorkflow(error => Assert.Fail(error.ToString()));
        var run = workflow.RunAsync(true, () => backend, states.Add, deadline.Token);
        Assert.Equal(1, backend.InstallRequests);
        deadline.Cancel();
        Assert.Equal(StoreUpdateState.Unknown, await run);
        Assert.Equal(StoreUpdateState.Busy,
            await workflow.RunAsync(true, () => backend, _ => Assert.Fail(), CancellationToken.None));
        install.SetResult(StoreUpdateState.Completed);
        await WaitForIdleAsync(workflow);
        Assert.Equal(1, backend.InstallRequests);
        Assert.Equal([StoreUpdateState.Checking, StoreUpdateState.Installing], states);
    }

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_STORE_TIMEOUT_SECONDS"), out var seconds)
            && seconds > 0 ? seconds : 30);

    private static async Task WaitForIdleAsync(StoreUpdateWorkflow workflow)
    {
        using var timeout = new CancellationTokenSource(CompletionTimeout);
        while (workflow.IsRunning)
            // test-timing-exception: Bounded polling of native-operation completion, not a fixed settling delay.
            await Task.Delay(PollInterval, timeout.Token);
    }

    [Fact]
    public async Task LostInstallResultIsUnknownRatherThanFailedOrCompleted()
    {
        var failure = new COMException("Store connection lost");
        var errors = new List<Exception>();
        var backend = new Backend { Installation = Task.FromException<StoreUpdateState>(failure) };
        var workflow = new StoreUpdateWorkflow(errors.Add);
        Assert.Equal(StoreUpdateState.Unknown,
            await workflow.RunAsync(true, () => backend, _ => { }, CancellationToken.None));
        Assert.Equal([failure], errors);
        Assert.Equal(1, backend.InstallRequests);
    }

    private sealed class Backend : IStoreUpdateBackend
    {
        public Task<bool> Available { get; init; } = Task.FromResult(true);
        public Task<StoreUpdateState> Installation { get; init; } = Task.FromResult(StoreUpdateState.Completed);
        public int InstallRequests { get; private set; }
        public Task<bool> CheckAsync() => Available;
        public Task<StoreUpdateState> InstallAsync()
        {
            InstallRequests++;
            return Installation;
        }
    }
}
