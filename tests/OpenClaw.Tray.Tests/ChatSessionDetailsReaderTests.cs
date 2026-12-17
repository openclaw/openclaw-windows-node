// Exercises Session details reads through the real authenticated fixture socket, not injected rows,
// and the pure People projection and failure classification applied to Gateway payloads.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Dashboards;
using OpenClaw.TestSupport;
using OpenClaw.TestSupport.Gateway;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

[Collection("Chat telemetry")]
public sealed class ChatSessionDetailsReaderTests
{
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);

    [Fact]
    public void CompletedProcessesDoNotMakeTheDetailsCardAvailable()
    {
        var snapshot = ChatSessionDetailsSnapshot.Loading("parent") with
        {
            Processes = new(ChatSessionDetailsReadState.Available,
                new ChatSessionDetailsProcesses([new("Indexer", "completed", 1, 2)], IsTruncated: false)),
        };
        Assert.False(snapshot.HasContent);

        snapshot = snapshot with
        {
            Processes = new(ChatSessionDetailsReadState.Available,
                new ChatSessionDetailsProcesses([new("Worker", "running", 1, null)], IsTruncated: false)),
        };
        Assert.True(snapshot.HasContent);
    }

    [Fact]
    public void ProgressCardEventsMatchTheResolvedAgentScopedSessionKey()
    {
        var thread = new ChatThread { Id = "global", Title = "Main" };
        var defaults = new BoardSessionDefaults("main", "main", "agent:main:main");

        Assert.True(ChatSessionDetailsReader.ProgressCardEventMatchesThread(
            "agent:main:global", thread, defaults));
        Assert.False(ChatSessionDetailsReader.ProgressCardEventMatchesThread(
            "agent:research:global", thread, defaults));
    }

    [Theory]
    [InlineData(false, 0, false, false, null)]
    [InlineData(true, 0, false, false, null)]
    [InlineData(false, 105, false, false, null)]
    [InlineData(false, 0, true, false, null)]
    [InlineData(false, 0, false, true, null)]
    [InlineData(false, 0, false, false, "agentId outside caller scope")]
    public async Task Bind_ReadsEachAdvertisedSectionForTheSelectedSessionAndRetriesOnlyTheFailedDiff(
        bool rejectSessionScopedCronFilters,
        int additionalChildren,
        bool keepDiffPending,
        bool omitCronPagingMetadata,
        string? cronListInvalidRequestMessage)
    {
        var scenario = GatewayScenario.CreateSessionDetails(additionalChildren);
        scenario.RejectSessionScopedCronFilters = rejectSessionScopedCronFilters;
        scenario.OmitCronPagingMetadata = omitCronPagingMetadata;
        scenario.CronListInvalidRequestMessage = cronListInvalidRequestMessage;
        scenario.SessionDetailsDiffRemainsPending = keepDiffPending;
        scenario.Boards!.DropNextRefreshAcknowledgment = true;
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;

        using var reader = new ChatSessionDetailsReader();
        var sessionListReadsBeforeDetails = Count(server, "sessions.list");
        var detailsSourceCurrent = false;
        reader.Bind(provider, thread, visible: true, () => detailsSourceCurrent);
        detailsSourceCurrent = true;
        reader.Bind(provider, thread, visible: true, () => detailsSourceCurrent);
        await WaitForAsync("every section to settle", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));
        var details = reader.Snapshot!;

        Assert.Equal(additionalChildren > 0 ? 2 : 1,
            Count(server, "sessions.list") - sessionListReadsBeforeDetails);
        Assert.Equal(new ChatSessionDetailsIdentity("profile", scenario.AuthenticatedProfileId), details.Viewer);
        Assert.Equal(ChatSessionDetailsReadState.Available, details.People.State);
        Assert.Equal(new[]
        {
            new ChatSessionDetailsPerson("Owner", "Fixture Owner", null, new("profile", GatewayScenario.OwnerProfileId)),
            new ChatSessionDetailsPerson("Created by", "Fixture Main", null, new("agent", "main")),
            new ChatSessionDetailsPerson("Participant", "Fixture Research", null, new("agent", "research")),
        }, details.People.Value!.People);
        Assert.Equal((3, 0), (details.People.Value.ListedParticipants, details.People.Value.UnlistedParticipants));
        Assert.Equal(ChatSessionDetailsReadState.Available, details.Children.State);
        // The roster admits only subagents, so the running non-subagent child neither counts nor reveals the card.
        var expectedChildren = 8 + additionalChildren;
        Assert.Equal(expectedChildren, details.Children.Value!.Rows.Count);
        Assert.All(details.Children.Value.Rows, child => Assert.True(child.IsGatewayListed));
        Assert.DoesNotContain(details.Children.Value.Rows,
            child => child.Id == GatewayScenario.SessionDetailsNonSubagentChildKey);
        Assert.Contains(details.Children.Value.Rows, child =>
            child.Id == "agent:main:fixture-child" && child.Title == "Prepare fixture notes");
        Assert.Contains(details.Children.Value.Rows, child =>
            child.Id == "agent:research:fixture-child-8" && child.AgentId == "research");
        var subagents = ChatSubagentPresentation.Project(details.Children.Value.Rows, DateTimeOffset.UtcNow);
        Assert.Equal(2, subagents.Running.Count(row => row.Status == ChatSubagentStatus.Working));
        Assert.Equal(2, subagents.Running.Count(row => row.Status == ChatSubagentStatus.Queued));
        Assert.Equal(4 + additionalChildren, subagents.Finished.Count);
        Assert.True(details.Children.Value.IsComplete);
        Assert.Equal(ChatSessionDetailsReadState.Unavailable, details.Diff.State);
        Assert.Null(details.Diff.Value);
        Assert.Equal(ChatSessionDetailsReadState.Available, details.Processes.State);
        Assert.Equal(["Gateway worker", "Workspace indexer"], details.Processes.Value!.Rows.Select(row => row.Name));
        Assert.Equal(["running", "completed"], details.Processes.Value.Rows.Select(row => row.Status));
        Assert.Null(details.Processes.Value.Rows[0].EndedAt);
        Assert.NotNull(details.Processes.Value.Rows[1].EndedAt);
        Assert.Equal(ChatSessionDetailsReadState.Available, details.Outputs.State);
        Assert.Equal(["fixture-session-notes", "fixture-run-summary"], details.Outputs.Value!.Artifacts.Select(item => item.Id));
        Assert.True(details.Outputs.Value.IsComplete);
        Assert.Equal(ChatSessionDetailsReadState.Available, details.Progress.State);
        Assert.Equal(1, details.Progress.Value!.Revision);
        if (rejectSessionScopedCronFilters)
        {
            Assert.Equal(ChatSessionDetailsReadState.Unsupported, details.Automations.State);
            Assert.Null(details.Automations.Value);
            Assert.Equal(1, Count(server, "cron.list"));
        }
        else if (cronListInvalidRequestMessage is not null)
        {
            Assert.Equal(ChatSessionDetailsReadState.Failed, details.Automations.State);
        }
        else if (omitCronPagingMetadata)
        {
            Assert.Equal(ChatSessionDetailsReadState.Partial, details.Automations.State);
            Assert.False(details.Automations.Value!.IsComplete);
            Assert.Null(details.Automations.Value.TotalCount);
        }
        else
        {
            Assert.Equal(ChatSessionDetailsReadState.Available, details.Automations.State);
            Assert.Contains(details.Automations.Value!.Jobs, job => job.Id == "morning-brief");
            Assert.Contains(details.Automations.Value.Jobs, job => job.Id == "cross-agent-session-brief");
            Assert.True(details.Automations.Value.IsComplete);
        }
        if (!rejectSessionScopedCronFilters && cronListInvalidRequestMessage is null)
        {
            Assert.Null(scenario.LastCronListFilters?.AgentId);
            Assert.Equal(GatewayScenario.MainSessionKey, scenario.LastCronListFilters?.SessionKey);
            Assert.Equal("main", scenario.LastCronListFilters?.SessionAgentId);
        }

        string[] sectionReads = ["sessions.describe", "sessions.processes.list", "artifacts.list", "progressCard.get"];
        Assert.All(sectionReads, method => Assert.Equal(1, Count(server, method)));
        Assert.Equal(1, Count(server, "sessions.diff"));

        reader.Retry(ChatSessionDetailsReader.DetailsSection.Diff);
        if (keepDiffPending)
        {
            await WaitForAsync("the computing diff to report pending", handler => reader.Changed += handler,
                handler => reader.Changed -= handler,
                () => reader.Snapshot?.Diff.State == ChatSessionDetailsReadState.Pending);
            var diffReadsAtPending = Count(server, "sessions.diff");
            // Like the web, a computing summary polls again on its own while Details stays open.
            await WaitForAsync("the computing diff to poll again", handler => reader.Changed += handler,
                handler => reader.Changed -= handler,
                () => Count(server, "sessions.diff") > diffReadsAtPending);
            scenario.SessionDetailsDiffRemainsPending = false;
        }
        await WaitForAsync("the diff counts", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Diff.State == ChatSessionDetailsReadState.Available);
        Assert.Equal(new ChatSessionDetailsDiff(8, 2), reader.Snapshot!.Diff.Value);
        var diffReadsWithCounts = Count(server, "sessions.diff");
        if (!keepDiffPending)
            Assert.Equal(4, diffReadsWithCounts);

        Assert.True(reader.CanRefreshProgress);
        Assert.True(reader.CanClearProgress);
        var progressReadsAtInitialLoad = Count(server, "progressCard.get");
        reader.RefreshProgress();
        await WaitForAsync("the uncertain refresh outcome", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.OutcomeUnconfirmed);
        reader.RefreshProgress();
        await WaitForAsync("the accepted refresh request", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Refreshing
                && scenario.Boards.RefreshCalls == 2);
        reader.Bind(provider, thread, visible: false, () => true);
        await server.CompleteProgressRefreshAsync(GatewayScenario.MainSessionKey);
        await WaitForAsync("the hidden refresh completion", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Idle
                && reader.Snapshot?.Progress is { State: ChatSessionDetailsReadState.Available, Value.Revision: 2 });
        Assert.Equal(2, scenario.Boards.RefreshCalls);
        Assert.Equal(2, Count(server, "progressCard.refresh"));
        Assert.Equal(scenario.Boards.RefreshIdempotencyKeys[0], scenario.Boards.RefreshIdempotencyKeys[1]);
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("the reopened details sections to refresh", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot)
                && reader.Snapshot?.Progress is { State: ChatSessionDetailsReadState.Available, Value.Revision: 2 });
        Assert.Equal(rejectSessionScopedCronFilters ? 1 : 2, Count(server, "cron.list"));

        reader.RefreshProgress();
        await WaitForAsync("a new refresh request", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Refreshing
                && scenario.Boards.RefreshCalls == 3);
        Assert.NotEqual(scenario.Boards.RefreshIdempotencyKeys[1], scenario.Boards.RefreshIdempotencyKeys[2]);
        await server.CompleteProgressRefreshAsync(GatewayScenario.MainSessionKey);
        await WaitForAsync("the new refresh card revision", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Idle
                && reader.Snapshot?.Progress is { State: ChatSessionDetailsReadState.Available, Value.Revision: 3 });

        scenario.Boards.SetProgressCard(GatewayScenario.MainSessionKey, 4, "A concurrent progress update.");
        reader.ClearProgress();
        await WaitForAsync("the stale clear to preserve the newer card", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Failed
                && reader.Snapshot?.Progress is { State: ChatSessionDetailsReadState.Available, Value.Revision: 4 });
        Assert.Equal(3, scenario.Boards.LastClearExpectedRevision);
        reader.ClearProgress();
        await WaitForAsync("the revision-guarded clear", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Idle
                && reader.Snapshot?.Progress.State == ChatSessionDetailsReadState.Empty);
        Assert.Equal(4, scenario.Boards.LastClearExpectedRevision);

        // Counts stop the polling, and reopening revalidates them once.
        Assert.Equal(diffReadsWithCounts + 1, Count(server, "sessions.diff"));
        Assert.All(sectionReads.Where(method => method != "progressCard.get"), method => Assert.Equal(2, Count(server, method)));
        Assert.True(Count(server, "progressCard.get") > progressReadsAtInitialLoad);
        var diffReadsBeforeSessionEvent = Count(server, "sessions.diff");
        var processReadsBeforeSessionEvent = Count(server, "sessions.processes.list");
        var outputReadsBeforeSessionEvent = Count(server, "artifacts.list");
        await server.NotifySessionChangedAsync("updated", "agent:research:fixture-child-8", "research");
        await WaitForAsync("the child roster refresh", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Children is { State: not ChatSessionDetailsReadState.Loading }
                && reader.Snapshot.Children.Value?.Rows.Count == expectedChildren);
        Assert.Equal(diffReadsBeforeSessionEvent, Count(server, "sessions.diff"));
        Assert.Equal(processReadsBeforeSessionEvent, Count(server, "sessions.processes.list"));
        Assert.Equal(outputReadsBeforeSessionEvent, Count(server, "artifacts.list"));

        if (!rejectSessionScopedCronFilters && cronListInvalidRequestMessage is null)
        {
            var cronReads = Count(server, "cron.list");
            await server.PublishCronChangedAsync("morning-brief");
            await WaitForAsync("the matching automation refresh", handler => reader.Changed += handler,
                handler => reader.Changed -= handler,
                () => Count(server, "cron.list") > cronReads
                    && reader.Snapshot?.Automations.State != ChatSessionDetailsReadState.Loading);

            scenario.SetCronJobSessionKey("cross-agent-session-brief", GatewayScenario.OtherSessionKey);
            cronReads = Count(server, "cron.list");
            await server.PublishCronInventoryChangedAsync();
            await WaitForAsync("scheduler inventory invalidation", handler => reader.Changed += handler,
                handler => reader.Changed -= handler,
                () => Count(server, "cron.list") > cronReads
                    && reader.Snapshot?.Automations is { State: not ChatSessionDetailsReadState.Loading }
                    && reader.Snapshot.Automations.Value?.Jobs.All(job => job.Id != "cross-agent-session-brief") == true);

            scenario.SetCronJobOwner("unrelated-session-brief", "research");
            scenario.SetCronJobSessionKey("unrelated-session-brief", GatewayScenario.MainSessionKey);
            cronReads = Count(server, "cron.list");
            await server.NotifySessionChangedAsync("cron-binding", GatewayScenario.MainSessionKey, "main");
            await WaitForAsync("session cron-binding refresh", handler => reader.Changed += handler,
                handler => reader.Changed -= handler,
                () => Count(server, "cron.list") > cronReads
                    && reader.Snapshot?.Automations is { State: not ChatSessionDetailsReadState.Loading }
                    && reader.Snapshot.Automations.Value?.Jobs.Any(job => job.Id == "unrelated-session-brief"
                        && job.AgentId == "research") == true);
        }
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task RecomputingDiffKeepsTheLastCountsUntilNewCountsArrive()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;

        using var reader = new ChatSessionDetailsReader();
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));
        reader.Retry(ChatSessionDetailsReader.DetailsSection.Diff);
        await WaitForAsync("the first counts", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Diff.State == ChatSessionDetailsReadState.Available);

        var published = new List<ChatSessionDetailsSection<ChatSessionDetailsDiff>>();
        EventHandler record = (_, _) =>
        {
            if (reader.Snapshot is { } snapshot)
                lock (published) published.Add(snapshot.Diff);
        };
        reader.Changed += record;
        scenario.SessionDetailsDiffRemainsPending = true;
        reader.Bind(provider, thread, visible: false, () => true);
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("the recomputing diff", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Diff.State == ChatSessionDetailsReadState.Pending);
        scenario.SessionDetailsDiffRemainsPending = false;
        await WaitForAsync("the recomputed counts", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Diff.State == ChatSessionDetailsReadState.Available);
        reader.Changed -= record;

        lock (published)
        {
            Assert.Contains(published, diff => diff.State == ChatSessionDetailsReadState.Pending);
            Assert.All(published, diff => Assert.Equal(new ChatSessionDetailsDiff(8, 2), diff.Value));
        }
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task InvalidationBurstsCoalesceAndStaleHistoryReadsCanRecover()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;

        using var reader = new ChatSessionDetailsReader();
        var sourceCurrent = true;
        reader.Bind(provider, thread, visible: true, () => sourceCurrent);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));

        var initialCronReads = Count(server, "cron.list");
        server.HoldResponses("cron.list");
        const int EventBurstCount = 10;
        var eventBurstCount = 0;
        using var burstCancellation = new CancellationTokenSource();
        var eventBurst = Task.Run(async () =>
        {
            using var cadence = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            try
            {
                for (var index = 0; index < EventBurstCount; index++)
                {
                    await server.PublishCronChangedAsync("morning-brief");
                    Interlocked.Increment(ref eventBurstCount);
                    if (index + 1 < EventBurstCount)
                        await cadence.WaitForNextTickAsync(burstCancellation.Token);
                }
            }
            catch (OperationCanceledException) when (burstCancellation.IsCancellationRequested)
            {
            }
        });
        var responsesHeld = true;
        try
        {
            await server.WaitForRequestAsync("cron.list", occurrence: initialCronReads + 1)
                .WaitAsync(StepTimeout);
            Assert.True(Volatile.Read(ref eventBurstCount) > 1);
            Assert.False(eventBurst.IsCompleted, "The refresh must start while the event burst is still active.");
            await eventBurst;
            server.ReleaseResponses("cron.list");
            responsesHeld = false;
        }
        finally
        {
            burstCancellation.Cancel();
            if (!eventBurst.IsCompleted)
                await eventBurst;
            if (responsesHeld)
                server.ReleaseResponses("cron.list");
        }
        await server.WaitForRequestAsync("cron.list", occurrence: initialCronReads + 2).WaitAsync(StepTimeout);
        await WaitForAsync("coalesced automation reads", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => Settled(reader.Snapshot) && Count(server, "cron.list") >= initialCronReads + 2);

        var describeReads = Count(server, "sessions.describe");
        server.HoldResponses("sessions.describe");
        await server.NotifySessionChangedAsync("updated", GatewayScenario.MainSessionKey, "main");
        await server.WaitForRequestAsync("sessions.describe", occurrence: describeReads + 1).WaitAsync(StepTimeout);
        sourceCurrent = false;
        server.ReleaseResponses("sessions.describe");
        await WaitForAsync("stale detail read to retire", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.People.State == ChatSessionDetailsReadState.Unavailable);
        Assert.False(reader.CanRefreshProgress);

        sourceCurrent = true;
        reader.Bind(provider, thread, visible: true, () => sourceCurrent);
        await WaitForAsync("details to recover after history becomes current", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => Settled(reader.Snapshot)
                && reader.Snapshot?.People.State == ChatSessionDetailsReadState.Available);
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task SessionResetDuringReadFencesTheOldSameKeyResponse()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;
        var originalReset = provider.GetResetGeneration(thread.Id);
        var originalSessionId = provider.GetSessionId(thread.Id);

        using var reader = new ChatSessionDetailsReader();
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));
        var describeReads = Count(server, "sessions.describe");
        server.HoldResponses("sessions.describe");
        await server.NotifySessionChangedAsync("updated", thread.Id, thread.AgentId);
        await server.WaitForRequestAsync("sessions.describe", occurrence: describeReads + 1).WaitAsync(StepTimeout);

        var resetRequestTask = server.WaitForCompletedRequestAsync("sessions.reset");
        Assert.True(await client.ResetSessionAsync(thread.Id));
        Assert.Equal("ok", (await resetRequestTask.WaitAsync(StepTimeout)).Outcome);
        await WaitForAsync("same-key reset generation", handler => provider.Changed += handler.Invoke,
            handler => provider.Changed -= handler.Invoke,
            () => provider.GetResetGeneration(thread.Id) > originalReset);
        Assert.Null(provider.GetSessionId(thread.Id));
        Assert.NotNull(originalSessionId);
        reader.Bind(provider, thread, visible: true, () => true);
        Assert.Null(reader.Snapshot);

        server.ReleaseResponses("sessions.describe");
        await server.WaitForCompletedRequestAsync("sessions.describe", occurrence: describeReads + 1)
            .WaitAsync(StepTimeout);
        await client.DisconnectAsync();
        Assert.Null(reader.Snapshot);
        Assert.Empty(server.UnexpectedRequests);
    }

    [Fact]
    public async Task TerminalProgressRefreshFailureRetiresItsIdempotencyKey()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;

        using var reader = new ChatSessionDetailsReader();
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));
        scenario.Boards!.FailNextRefreshTerminal = true;
        reader.RefreshProgress();
        await WaitForAsync("terminal refresh failure", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Failed
                && scenario.Boards.RefreshCalls == 1);
        var failedKey = Assert.Single(scenario.Boards.RefreshIdempotencyKeys);

        reader.RefreshProgress();
        await WaitForAsync("retry with a new refresh identity", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Refreshing
                && scenario.Boards.RefreshCalls == 2);
        var retryKey = scenario.Boards.RefreshIdempotencyKeys[1];
        Assert.NotEqual(failedKey, retryKey);
        Assert.Equal([retryKey], scenario.Boards.PendingRefreshIdempotencyKeys);
        await server.CompleteProgressRefreshAsync(thread.Id);
        await WaitForAsync("new progress revision after retry", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.ProgressActionState == ChatSessionDetailsProgressActionState.Idle
                && reader.Snapshot?.Progress is { State: ChatSessionDetailsReadState.Available, Value.Revision: 2 });
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task ProcessEventsRefreshOnlyTheMatchingSessionProcesses()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;

        using var reader = new ChatSessionDetailsReader(Timeout.InfiniteTimeSpan);
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));
        string[] otherReads = ["sessions.describe", "sessions.diff", "artifacts.list"];
        var otherCounts = otherReads.Select(method => Count(server, method)).ToArray();
        var processReads = Count(server, "sessions.processes.list");
        var cronReads = Count(server, "cron.list");

        // Both events share one debounce, so the scheduler read is a barrier for a wrongly accepted process event.
        await server.PublishSessionProcessesChangedAsync(GatewayScenario.OtherSessionKey, "research");
        await server.PublishCronInventoryChangedAsync();
        await WaitForAsync("the barrier automation read", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => Count(server, "cron.list") > cronReads && Settled(reader.Snapshot));
        Assert.Equal(processReads, Count(server, "sessions.processes.list"));

        // A bare key belongs to its agent, as in the web's conversation match.
        await server.PublishSessionProcessesChangedAsync("main", "main");
        await WaitForAsync("the matching process refresh", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => Count(server, "sessions.processes.list") > processReads && Settled(reader.Snapshot));
        Assert.Equal(otherCounts, otherReads.Select(method => Count(server, method)));
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task ObsoleteDeniedProcessesReadDoesNotStopReplacementBindingPolling()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;
        var interval = TimeSpan.FromSeconds(2);

        using var reader = new ChatSessionDetailsReader(interval);
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));

        var replacementProcessesPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowObsoleteCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var obsoleteCallbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long replacementProcessesPublishedAt = 0;
        var rebindStarted = 0;
        void OnChanged(object? sender, EventArgs args)
        {
            var snapshot = reader.Snapshot;
            if (snapshot?.Processes.State == ChatSessionDetailsReadState.Denied
                && Interlocked.CompareExchange(ref rebindStarted, 1, 0) == 0)
            {
                reader.Bind(provider, null, visible: true, sourceCurrent: static () => true);
                scenario.SessionDetailsProcessesErrorCode = null;
                reader.Bind(provider, thread, visible: true, sourceCurrent: static () => true);
                allowObsoleteCallback.Task.GetAwaiter().GetResult();
                obsoleteCallbackReturned.TrySetResult();
            }
            else if (Volatile.Read(ref rebindStarted) == 1
                && snapshot is { Processes.State: ChatSessionDetailsReadState.Available })
            {
                Interlocked.CompareExchange(ref replacementProcessesPublishedAt, Stopwatch.GetTimestamp(), 0);
                replacementProcessesPublished.TrySetResult();
            }
        }

        reader.Changed += OnChanged;
        try
        {
            scenario.SessionDetailsProcessesErrorCode = "FORBIDDEN";
            await server.PublishSessionProcessesChangedAsync("main", "main");
            await replacementProcessesPublished.Task.WaitAsync(StepTimeout);
            var scheduleDeadline = interval / 2;
            Assert.True(SpinWait.SpinUntil(() => reader.HasScheduledProcessRefresh, scheduleDeadline),
                "The replacement timer was not installed.");
            Assert.True(Stopwatch.GetElapsedTime(Volatile.Read(ref replacementProcessesPublishedAt)) < scheduleDeadline,
                "The replacement timer must be installed before it can expire.");
            allowObsoleteCallback.TrySetResult();
            await obsoleteCallbackReturned.Task.WaitAsync(StepTimeout);

            var processReads = Count(server, "sessions.processes.list");
            await server.WaitForRequestAsync("sessions.processes.list", occurrence: processReads + 1)
                .WaitAsync(interval * 4);
            await WaitForAsync("replacement process polling", handler => reader.Changed += handler,
                handler => reader.Changed -= handler,
                () => Settled(reader.Snapshot)
                    && reader.Snapshot?.Processes.State == ChatSessionDetailsReadState.Available
                    && Count(server, "sessions.processes.list") > processReads);
            Assert.Empty(server.UnexpectedRequests);
        }
        finally
        {
            allowObsoleteCallback.TrySetResult();
            reader.Changed -= OnChanged;
            reader.Bind(provider, thread, visible: false, sourceCurrent: static () => true);
        }

        await client.DisconnectAsync();
    }

    [Fact]
    public async Task ProcessPollingKeepsRowsThroughFailuresAndStopsWhenDeniedOrHidden()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;
        var interval = TimeSpan.FromMilliseconds(300);

        using var reader = new ChatSessionDetailsReader(interval);
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));
        var rows = reader.Snapshot!.Processes.Value!.Rows;

        scenario.SessionDetailsProcessesErrorCode = "FIXTURE_PROCESS_FAILURE";
        await WaitForAsync("a failed poll", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Processes.State == ChatSessionDetailsReadState.Failed);
        Assert.Equal(rows, reader.Snapshot!.Processes.Value!.Rows);

        scenario.SessionDetailsProcessesErrorCode = null;
        await WaitForAsync("polling to recover after the failure", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Processes.State == ChatSessionDetailsReadState.Available);

        scenario.SessionDetailsProcessesErrorCode = "FORBIDDEN";
        await WaitForAsync("a denied poll to clear the rows", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Processes is { State: ChatSessionDetailsReadState.Denied, Value: null });
        scenario.SessionDetailsProcessesErrorCode = null;
        var deniedReads = Count(server, "sessions.processes.list");
        await Task.Delay(interval * 4); // test-timing-exception: negative probe that a denial stops the process poll
        Assert.Equal(deniedReads, Count(server, "sessions.processes.list"));
        Assert.Equal(ChatSessionDetailsReadState.Denied, reader.Snapshot!.Processes.State);

        // An explicit invalidation still reads again after a denial.
        await server.PublishSessionProcessesChangedAsync(GatewayScenario.MainSessionKey, "main");
        await WaitForAsync("the event-driven read after denial", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Processes.State == ChatSessionDetailsReadState.Available);
        Assert.Equal(rows, reader.Snapshot!.Processes.Value!.Rows);

        // That read resumed polling. Hiding the card during the next poll read stops polling.
        var polls = Count(server, "sessions.processes.list");
        server.HoldResponses("sessions.processes.list");
        var responsesHeld = true;
        try
        {
            await server.WaitForRequestAsync("sessions.processes.list", occurrence: polls + 1).WaitAsync(StepTimeout);
            reader.Bind(provider, thread, visible: false, () => true);
            server.ReleaseResponses("sessions.processes.list");
            responsesHeld = false;
        }
        finally
        {
            if (responsesHeld)
                server.ReleaseResponses("sessions.processes.list");
        }
        var hiddenReads = Count(server, "sessions.processes.list");
        await Task.Delay(interval * 4); // test-timing-exception: negative probe that a hidden card stops the process poll
        Assert.Equal(hiddenReads, Count(server, "sessions.processes.list"));
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task ExpiredReadBudgetResumesProcessPolling()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;

        using var reader = new ChatSessionDetailsReader(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1));
        server.HoldResponses("sessions.processes.list");
        var responsesHeld = true;
        try
        {
            reader.Bind(provider, thread, visible: true, () => true);
            await WaitForAsync("the read budget to expire", handler => reader.Changed += handler,
                handler => reader.Changed -= handler,
                () => reader.Snapshot?.Processes.State == ChatSessionDetailsReadState.Unavailable);
            server.ReleaseResponses("sessions.processes.list");
            responsesHeld = false;
        }
        finally
        {
            if (responsesHeld)
                server.ReleaseResponses("sessions.processes.list");
        }

        // No result was published for the expired read, so only resumed polling can recover the rows.
        await WaitForAsync("the resumed process poll", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Processes is { State: ChatSessionDetailsReadState.Available, Value.Rows.Count: > 0 });
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task RetryRereadsAFailedSectionOnly()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        scenario.CronListInvalidRequestMessage = "Synthetic scheduler failure.";
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;

        using var reader = new ChatSessionDetailsReader(Timeout.InfiniteTimeSpan);
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("initial details", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));
        Assert.Equal(ChatSessionDetailsReadState.Failed, reader.Snapshot!.Automations.State);
        var cronReads = Count(server, "cron.list");
        var describeReads = Count(server, "sessions.describe");

        // An available section offers no retry, so the request is a no-op.
        reader.Retry(ChatSessionDetailsReader.DetailsSection.People);
        scenario.CronListInvalidRequestMessage = null;
        reader.Retry(ChatSessionDetailsReader.DetailsSection.Automations);
        await WaitForAsync("the retried automations", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => reader.Snapshot?.Automations.State == ChatSessionDetailsReadState.Available);
        Assert.Equal(cronReads + 1, Count(server, "cron.list"));
        Assert.Equal(describeReads, Count(server, "sessions.describe"));
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task LaterChildPageFailureKeepsTheLoadedSubagentsAsAnIncompleteRoster()
    {
        var scenario = GatewayScenario.CreateSessionDetails(additionalChildren: 105);
        scenario.FailLaterSpawnedSessionPages = true;
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;
        var sessionListReadsBeforeDetails = Count(server, "sessions.list");

        using var reader = new ChatSessionDetailsReader();
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("every section to settle", handler => reader.Changed += handler,
            handler => reader.Changed -= handler, () => Settled(reader.Snapshot));

        // The first page holds 100 subagents; the failed second page must not discard them.
        var children = reader.Snapshot!.Children;
        Assert.Equal(2, Count(server, "sessions.list") - sessionListReadsBeforeDetails);
        Assert.Equal(ChatSessionDetailsReadState.Partial, children.State);
        Assert.Equal(100, children.Value!.Rows.Count);
        Assert.True(ChatSubagentPresentation.IsRosterIncomplete(children.State, children.Value));
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task DroppedReadSettlesAndRebindAfterReconnectReloadsTheDetails()
    {
        var scenario = GatewayScenario.CreateSessionDetails();
        await using var gateway = await DetailsGateway.StartAsync(scenario);
        var (server, client, provider, thread) = gateway;
        var droppedEpoch = provider.ToolOutputConnectionEpoch;

        using var reader = new ChatSessionDetailsReader();
        var describeReads = Count(server, "sessions.describe");
        server.HoldResponses("sessions.describe");
        try
        {
            reader.Bind(provider, thread, visible: true, () => true);
            await server.WaitForRequestAsync("sessions.describe", occurrence: describeReads + 1).WaitAsync(StepTimeout);
            await server.CloseConnectionsAsync();
            await WaitForAsync("the dropped read to settle instead of loading forever",
                handler => reader.Changed += handler, handler => reader.Changed -= handler,
                () => reader.Snapshot?.People.State == ChatSessionDetailsReadState.Unavailable);
            await WaitForAsync("the automatic reconnect", handler => SubscribeReady(provider, handler),
                handler => UnsubscribeReady(provider, handler),
                () => provider.ToolOutputConnectionEpoch != droppedEpoch && IsReady(provider));
        }
        finally
        {
            server.ReleaseResponses("sessions.describe");
        }

        // The root rebinds when the provider changes; the new connection must start a fresh read.
        reader.Bind(provider, thread, visible: true, () => true);
        await WaitForAsync("details from the new connection", handler => reader.Changed += handler,
            handler => reader.Changed -= handler,
            () => Settled(reader.Snapshot) && reader.Snapshot?.People.State == ChatSessionDetailsReadState.Available);
        Assert.Equal(new[]
        {
            new ChatSessionDetailsPerson("Owner", "Fixture Owner", null, new("profile", GatewayScenario.OwnerProfileId)),
            new ChatSessionDetailsPerson("Created by", "Fixture Main", null, new("agent", "main")),
            new ChatSessionDetailsPerson("Participant", "Fixture Research", null, new("agent", "research")),
        }, reader.Snapshot!.People.Value!.People);
        Assert.True(Count(server, "sessions.describe") >= describeReads + 2);
        Assert.Empty(server.UnexpectedRequests);
        await client.DisconnectAsync();
    }

    [Fact]
    public void ParsePeople_KeepsIdentityLessOwnerAndCreatorAsTextAndHidesUnidentifiedParticipants()
    {
        var people = Parse("""
            { "owner": { "actor": { "type": "human" } }, "createdActor": { "type": "agent", "id": "builder" },
              "participants": [ { "label": "Unidentified" }, "not-an-object" ], "participantCount": 2 }
            """);
        Assert.Equal(new[]
        {
            new ChatSessionDetailsPerson("Owner", "human", null, null),
            new ChatSessionDetailsPerson("Created by", "builder", null, null),
        }, people.People);
        Assert.Equal((2, 0), (people.ListedParticipants, people.UnlistedParticipants));
        Assert.False(people.IsEmpty);
        Assert.False(people.IsSelfOnly(new("profile", "builder")));
    }

    [Fact]
    public void ParsePeople_PrefersTheExpandedRosterAndMergesRepeatedIdentitiesIntoTheirFirstRole()
    {
        var people = Parse("""
            { "owner": { "actor": { "label": "Old name", "identity": { "type": "profile", "id": "p1" } } },
              "expandedParticipants": [
                { "label": "New name", "avatarUrl": "https://example.invalid/p1.png", "identity": { "type": "profile", "id": "p1" } },
                { "identity": { "type": "remote", "id": "r1", "pluginId": "slack", "domain": "example", "idKind": "user" } },
                { "label": "Unknown kind", "identity": { "type": "unknown", "id": "u1" } } ],
              "participants": [ { "label": "Ignored roster", "identity": { "type": "agent", "id": "ignored" } } ],
              "participantCount": 5 }
            """);
        Assert.Equal(new[]
        {
            new ChatSessionDetailsPerson("Owner", "New name", "https://example.invalid/p1.png", new("profile", "p1")),
            new ChatSessionDetailsPerson("Participant", null, null, new("remote", "r1", "slack", "example", "user")),
        }, people.People);
        Assert.Equal((3, 2), (people.ListedParticipants, people.UnlistedParticipants));
    }

    [Fact]
    public void ParseProcessesAndOutputs_KeepValidRowsWhenOneRowIsMalformed()
    {
        using var processes = JsonDocument.Parse("""
            { "processes": [
              { "name": "Worker", "status": "running", "startedAt": 10 },
              { "name": "Missing timestamp", "status": "running" } ] }
            """);
        var processSection = ChatSessionDetailsReader.ParseProcesses(processes.RootElement);
        Assert.Equal(ChatSessionDetailsReadState.Partial, processSection.State);
        Assert.Equal(["Worker"], processSection.Value!.Rows.Select(row => row.Name));

        using var outputs = JsonDocument.Parse("""
            { "artifacts": [
              { "id": "valid", "title": "Notes", "type": "file" },
              { "id": "missing-title", "type": "file" } ] }
            """);
        var outputSection = ChatSessionDetailsReader.ParseOutputs(outputs.RootElement);
        Assert.Equal(ChatSessionDetailsReadState.Partial, outputSection.State);
        Assert.Equal(["valid"], outputSection.Value!.Artifacts.Select(row => row.Id));
        Assert.False(outputSection.Value.IsComplete);
    }

    [Theory]
    [InlineData(@"C:\src\project\repo", "…\\project\\repo")]
    [InlineData(@"C:\repo", @"C:\repo")]
    [InlineData("C:/src/project/repo", "…\\project\\repo")]
    public void RepositoryDisplayPath_KeepsTheTailAndSeparators(string path, string expected) =>
        Assert.Equal(expected, ChatSessionDetailsPresentation.RepositoryDisplayPath(path));

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void IsSelfOnly_RequiresTheViewerAloneWithNobodyUnlisted(int participantCount, bool expected)
    {
        var people = Parse($$"""
            { "participants": [ { "label": "Me", "identity": { "type": "profile", "id": "viewer" } } ], "participantCount": {{participantCount}} }
            """);
        Assert.Equal(expected, people.IsSelfOnly(new("profile", "viewer")));
        Assert.False(people.IsSelfOnly(null));
    }

    [Theory]
    [InlineData("FORBIDDEN", "MISSING_SCOPE", nameof(ChatSessionDetailsReadState.Denied))]
    [InlineData("INVALID_REQUEST", "SESSION_PARTICIPATION_REQUIRED", nameof(ChatSessionDetailsReadState.Denied))]
    [InlineData("METHOD_NOT_FOUND", null, nameof(ChatSessionDetailsReadState.Unsupported))]
    [InlineData("UNAVAILABLE", null, nameof(ChatSessionDetailsReadState.Unavailable))]
    [InlineData("INVALID_REQUEST", null, nameof(ChatSessionDetailsReadState.Failed))]
    public void Failure_ClassifiesTheGatewayErrorCode(string code, string? detailCode, string expected)
    {
        var section = ChatSessionDetailsReader.Failure<ChatSessionDetailsDiff>(
            GatewayRequestErrors.Create("Synthetic failure.", code, detailCode));
        Assert.Equal(Enum.Parse<ChatSessionDetailsReadState>(expected), section.State);
        Assert.Null(section.Value);
    }

    private static ChatSessionDetailsPeople Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ChatSessionDetailsReader.ParsePeople(document.RootElement);
    }

    private static bool Settled(ChatSessionDetailsSnapshot? snapshot) => snapshot is not null
        && new[]
        {
            snapshot.People.State, snapshot.Children.State, snapshot.Diff.State, snapshot.Processes.State,
            snapshot.Outputs.State, snapshot.Progress.State, snapshot.Automations.State,
        }.All(state => state != ChatSessionDetailsReadState.Loading);

    private static int Count(FixtureGatewayServer server, string method) =>
        server.Requests.Count(request => request.Method == method);

    private static async Task WaitForAsync(
        string expectation, Action<EventHandler> subscribe, Action<EventHandler> unsubscribe, Func<bool> condition)
    {
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) => { if (condition()) met.TrySetResult(); };
        subscribe(handler);
        try
        {
            if (!condition())
                await met.Task.WaitAsync(StepTimeout);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"Timed out waiting for {expectation}.");
        }
        finally
        {
            unsubscribe(handler);
        }
    }

    // The reader neither verifies the profile nor waits for the session id; the root binds once both exist.
    private static bool IsReady(OpenClawChatDataProvider provider) =>
        provider.ToolDetailsProfileState.IsAvailable && provider.ToolOutputConnectionEpoch is not null
        && !string.IsNullOrWhiteSpace(provider.GetSessionId(GatewayScenario.MainSessionKey));

    private static void SubscribeReady(OpenClawChatDataProvider provider, EventHandler handler)
    {
        provider.ToolDetailsInvalidated += handler;
        provider.Changed += handler.Invoke;
    }

    private static void UnsubscribeReady(OpenClawChatDataProvider provider, EventHandler handler)
    {
        provider.ToolDetailsInvalidated -= handler;
        provider.Changed -= handler.Invoke;
    }

    /// <summary>
    /// Owns one authenticated fixture Gateway, its connected client and a loaded chat provider,
    /// disposing whatever was created if startup fails.
    /// </summary>
    private sealed class DetailsGateway : IAsyncDisposable
    {
        private readonly TempDirectory _temp = new("session-details-");
        private FixtureGatewayServer? _server;
        private OpenClawGatewayClient? _client;
        private GatewayClientChatBridge? _bridge;
        private OpenClawChatDataProvider? _provider;
        private ChatThread? _thread;

        public static async Task<DetailsGateway> StartAsync(GatewayScenario scenario)
        {
            var gateway = new DetailsGateway();
            try
            {
                await gateway.ConnectAsync(scenario);
                return gateway;
            }
            catch
            {
                await gateway.DisposeAsync();
                throw;
            }
        }

        public void Deconstruct(out FixtureGatewayServer server, out OpenClawGatewayClient client,
            out OpenClawChatDataProvider provider, out ChatThread thread) =>
            (server, client, provider, thread) = (_server!, _client!, _provider!, _thread!);

        private async Task ConnectAsync(GatewayScenario scenario)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var server = _server = await FixtureGatewayServer.StartAsync(scenario, token);
            var client = _client = new OpenClawGatewayClient(server.Endpoint.AbsoluteUri, token, NullLogger.Instance,
                identityPath: _temp.Combine("identity"), ignoreStoredDeviceToken: true, persistHandshakeDeviceTokens: false);
            var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.SessionsUpdated += (_, sessions) =>
            {
                if (sessions.Any(session => session.Key == GatewayScenario.MainSessionKey))
                    listed.TrySetResult();
            };
            await client.ConnectAsync();
            await listed.Task.WaitAsync(StepTimeout);
            _bridge = new GatewayClientChatBridge(client);
            var provider = _provider = new OpenClawChatDataProvider(_bridge, null, _temp.Combine("tools.json"),
                _temp.Combine("attachments.json"), _temp.Combine("last-chat.json"));
            var loaded = await provider.LoadAsync();
            await WaitForAsync("a verified profile and the main session id",
                handler => SubscribeReady(provider, handler), handler => UnsubscribeReady(provider, handler),
                () => IsReady(provider));
            _thread = Assert.Single(loaded.Threads, item => item.Id == GatewayScenario.MainSessionKey);
        }

        public async ValueTask DisposeAsync()
        {
            if (_provider is not null) await _provider.DisposeAsync();
            _bridge?.Dispose();
            _client?.Dispose();
            if (_server is not null) await _server.DisposeAsync();
            _temp.Dispose();
        }
    }
}
