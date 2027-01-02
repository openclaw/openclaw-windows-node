using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Chat;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public sealed class ChatQuestionCoordinatorTests
{
    [Fact]
    public void MalformedEvent_TriggersBoundedReadRecovery()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.ProtocolError();
        Assert.NotNull(owner.Snapshot().Error);
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request()]));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(owner.Snapshot().Error);
        Assert.Equal("request-1", Assert.Single(owner.Snapshot().Prompts).Request.Id);
        Assert.Equal(0, gateway.Resolutions);
    }

    [Fact]
    public void TombstoneCapacity_EvictsOldestResolution_NotReusedDictionarySlot()
    {
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        for (var i = 0; i < 260; i++)
            gateway.ResolveEvent($"request-{i}", "answered");
        gateway.Request(Request("request-257"));
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public void FailedRefresh_RetriesAtOneTwoFourSeconds_ThenEveryFourUntilRecovered()
    {
        var clock = new ManualTimeProvider();
        var calls = 0;
        var gateway = new Gateway { List = () =>
        {
            calls++;
            return Task.FromException<GatewayQuestionList>(new TimeoutException());
        }};
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(3, calls);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(4, calls);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(4, calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(5, calls);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(6, calls);
        Assert.Null(owner.Snapshot().Error);

        gateway.List = () =>
        {
            calls++;
            return Task.FromResult(new GatewayQuestionList(true, [Request()]));
        };
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(7, calls);
        Assert.Equal("request-1", Assert.Single(owner.Snapshot().Prompts).Request.Id);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(7, calls);
    }

    [Fact]
    public void ForbiddenList_StopsPollingUntilReconnect()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway { List = () => Task.FromException<GatewayQuestionList>(
            GatewayRequestErrors.Create("Session-scoped access requires a verified user profile.", "FORBIDDEN", null)) };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        Assert.Equal(1, gateway.Lists);

        // An unchanged denial is not retried on the transient-failure backoff.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, gateway.Lists);

        gateway.Status(false);
        gateway.Status(true);
        Assert.Equal(2, gateway.Lists);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, gateway.Lists);
    }

    private const string RaceTimeoutVariable = "OPENCLAW_TRAY_TEST_QUESTION_RACE_TIMEOUT_SECONDS";
    // A lost wake-up never completes, so a generous bound does not weaken the interleaving;
    // it only absorbs scheduling latency on loaded runners.
    private static readonly TimeSpan RaceHangGuard =
        int.TryParse(Environment.GetEnvironmentVariable(RaceTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForbiddenList_StartRacingConnectedCallbackDoesNotReadDeniedConnectionAgain(bool startReadsLast)
    {
        // Start and the Connected callback can both admit an automatic read once the callback has cleared any
        // earlier denial. Whichever of the two reads second must not read a connection the first found denied.
        // A Connected event that arrives only after a refusal is a connection change and reads once more.
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        // Only the first read is refused, so another read would fail transiently and resume polling.
        gateway.List = () => gateway.Lists == 1
            ? Task.FromException<GatewayQuestionList>(Forbidden())
            : Task.FromException<GatewayQuestionList>(new TimeoutException());
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        if (startReadsLast)
        {
            // Start's connection check outside its lock is held while the callback's read is refused.
            gateway.ConnectedRead = read =>
            {
                if (read == 2)
                    gateway.Status(true);
            };
            owner.Start();
        }
        else
        {
            // The callback is held between admitting its connection and reading, while Start's read is refused.
            using var checking = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            using var started = new ManualResetEventSlim();
            gateway.ConnectedRead = read =>
            {
                if (read != 2)
                    return;
                checking.Set();
                Assert.True(resume.Wait(RaceHangGuard));
            };
            var starting = Task.Factory.StartNew(() =>
            {
                try { owner.Start(); }
                finally { started.Set(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(checking.Wait(RaceHangGuard));
            var held = 0;
            owner.Changed += (_, _) =>
            {
                if (Interlocked.Exchange(ref held, 1) != 0)
                    return;
                resume.Set();
                Assert.True(started.Wait(RaceHangGuard));
            };
            gateway.Status(true);
            await starting.WaitAsync(RaceHangGuard);
        }

        // Step through the whole transient-failure backoff, then idle a minute.
        foreach (var seconds in new[] { 1, 2, 4, 4, 4, 60 })
            clock.Advance(TimeSpan.FromSeconds(seconds));
        Assert.Equal(1, gateway.Lists);

        // A new connection reads again and keeps the transient-failure backoff.
        gateway.Status(false);
        gateway.Status(true);
        Assert.Equal(2, gateway.Lists);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(3, gateway.Lists);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(4, gateway.Lists);
    }

    [Fact]
    public void UnavailableProfileList_KeepsTransientBackoff()
    {
        // The Gateway reports a profile it cannot load yet as retryable UNAVAILABLE, not as a FORBIDDEN denial.
        var clock = new ManualTimeProvider();
        var gateway = new Gateway { List = () => Task.FromException<GatewayQuestionList>(GatewayRequestErrors.Create(
            "Authenticated profile is unavailable.", "UNAVAILABLE", "AUTHENTICATED_PROFILE_UNAVAILABLE")) };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        foreach (var (seconds, lists) in new[] { (1, 2), (2, 3), (4, 4), (4, 5) })
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            Assert.Equal(lists, gateway.Lists);
        }
    }

    [Fact]
    public async Task ForbiddenList_CancelsRetryArmedWhileItWasInFlight()
    {
        var clock = new ManualTimeProvider();
        var list = new TaskCompletionSource<GatewayQuestionList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.List = () => list.Task;
        var refreshing = owner.RefreshAsync();
        // The protocol error arms a retry before the read is refused.
        gateway.ProtocolError();

        list.SetException(Forbidden());
        await refreshing;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, gateway.Lists);
    }

    [Theory]
    [InlineData("question")]
    [InlineData("protocol")]
    [InlineData("resolution")]
    public void ForbiddenList_LaterQuestionActivityDoesNotReadAgainUntilReconnect(string activity)
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        gateway.Request(Request("request-2"));
        gateway.List = () => Task.FromException<GatewayQuestionList>(Forbidden());
        gateway.Status(false);
        gateway.Status(true);
        var lists = gateway.Lists;
        Assert.All(owner.Snapshot().Prompts, prompt => Assert.Equal(ChatQuestionCoordinator.ReadError, prompt.Error));

        switch (activity)
        {
            case "protocol":
                gateway.ProtocolError();
                break;
            case "question":
                gateway.Request(Request("request-3"));
                break;
            default:
                // The Gateway settles one prompt while the other is still unread.
                gateway.ResolveEvent("request-1", "expired");
                Assert.Equal("expired",
                    owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "request-1").Request.Status);
                break;
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(lists, gateway.Lists);
        Assert.Equal(0, gateway.Reads);
        var unread = owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "request-2");
        Assert.True(unread.NeedsRefresh);
        Assert.Equal(ChatQuestionCoordinator.ReadError, unread.Error);

        gateway.Status(false);
        gateway.Status(true);
        Assert.Equal(lists + 1, gateway.Lists);
    }

    [Fact]
    public void ForbiddenList_QuestionExpiringUnreadShowsReadErrorWithoutReading()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway { List = () => Task.FromException<GatewayQuestionList>(Forbidden()) };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request() with { ExpiresAtMs = clock.GetUtcNow().AddSeconds(30).ToUnixTimeMilliseconds() });

        clock.Advance(TimeSpan.FromSeconds(31));
        clock.Advance(TimeSpan.FromMinutes(1));
        var expired = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(expired.LocallyExpired);
        // Nothing reads its outcome, so the panel must not keep promising a status check.
        Assert.Equal(ChatQuestionCoordinator.ReadError, expired.Error);
        Assert.Equal(1, gateway.Lists);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForbiddenList_UncertainAnswerShowsReadErrorAndKeepsFenceUntilReadSucceeds(bool alreadyTerminal)
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            List = () => Task.FromException<GatewayQuestionList>(Forbidden()),
            Resolve = (_, _) => Task.FromException<string>(
                alreadyTerminal ? new GatewayQuestionAlreadyTerminalException() : new TimeoutException()),
            Get = id => Task.FromResult(Request(id)),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        // ALREADY_TERMINAL reads that question directly once; a lost reply relies on question.list, which stays refused.
        var reads = alreadyTerminal ? 1 : 0;
        Assert.Equal(reads, gateway.Reads);

        // A denied connection cannot check the unconfirmed answer, so it shows the read error at once.
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(prompt.AwaitingResolution);
        Assert.Equal(ChatQuestionCoordinator.ReadError, prompt.Error);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(1, gateway.Resolutions);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, gateway.Lists);
        Assert.Equal(reads, gateway.Reads);

        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request()]));
        gateway.Status(false);
        gateway.Status(true);
        prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(prompt.NeedsRefresh);
        Assert.Equal("The answer was not confirmed. Checking its status.", prompt.Error);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(3, gateway.Lists);
    }

    [Fact]
    public async Task ForbiddenList_DenialDuringUncertainAnswerRecoveryShowsReadError()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway { Resolve = (_, _) => Task.FromException<string>(new TimeoutException()) };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal("The answer was not confirmed. Checking its status.", Assert.Single(owner.Snapshot().Prompts).Error);

        // The read that would settle the answer is refused, so nothing is left checking it.
        gateway.List = () => Task.FromException<GatewayQuestionList>(Forbidden());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, gateway.Lists);
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(prompt.AwaitingResolution);
        Assert.Equal(ChatQuestionCoordinator.ReadError, prompt.Error);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(1, gateway.Resolutions);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, gateway.Lists);
    }

    private static InvalidOperationException Forbidden() =>
        GatewayRequestErrors.Create("Session-scoped access requires a verified user profile.", "FORBIDDEN", null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Retry_IsCancelledOnDisconnectOrDispose(bool dispose)
    {
        var clock = new ManualTimeProvider();
        var calls = 0;
        var gateway = new Gateway { List = () =>
        {
            calls++;
            return Task.FromException<GatewayQuestionList>(new TimeoutException());
        }};
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        if (dispose) owner.Dispose();
        else gateway.Status(false);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Refresh_CoalescesConcurrentCalls_AndPublishesRecoveredSiblingsImmediately()
    {
        var slow = new TaskCompletionSource<GatewayQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request("slow"));
        gateway.Request(Request("answered"));
        gateway.Request(Request("missing"));
        gateway.Get = id => id switch
        {
            "slow" => slow.Task,
            "missing" => Task.FromException<GatewayQuestionRequest>(new GatewayQuestionUnavailableException()),
            _ => Task.FromResult(Request(id) with { Status = "answered" }),
        };
        var refreshing = owner.RefreshAsync();
        Assert.Same(refreshing, owner.RefreshAsync());
        Assert.False(refreshing.IsCompleted);
        Assert.Equal("answered", owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "answered").Request.Status);
        Assert.Equal("unavailable", owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "missing").Request.Status);
        slow.SetResult(Request("slow"));
        await refreshing;
        gateway.Request(Request("missing"));
        Assert.Equal("unavailable", owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "missing").Request.Status);
    }

    [Fact]
    public async Task FailedAnswer_AutoRefreshesStatus_WithoutResendingAnswer()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway { Resolve = (_, _) => Task.FromException<string>(new TimeoutException()) };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.True(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request() with { Status = "answered" }]));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.Equal(1, gateway.Resolutions);
    }

    [Fact]
    public async Task IndividualRecoveryFailure_DoesNotHideSuccess_AndRetriesOnlyRecovery()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request("retry"));
        gateway.Request(Request("answered"));
        gateway.Get = id => id == "retry"
            ? Task.FromException<GatewayQuestionRequest>(new TimeoutException())
            : Task.FromResult(Request(id) with { Status = "answered" });
        await owner.RefreshAsync();
        Assert.Equal("answered", owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "answered").Request.Status);
        Assert.True(owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "retry").NeedsRefresh);
        gateway.Get = id => Task.FromResult(Request(id) with { Status = "cancelled" });
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("cancelled", owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "retry").Request.Status);
        Assert.Equal(0, gateway.Resolutions);
    }

    [Fact]
    public async Task InFlightRefresh_ReschedulesExpiryRequestedAfterItsRevision()
    {
        var clock = new ManualTimeProvider();
        var delayedList = new TaskCompletionSource<GatewayQuestionList>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        var expiresAt = clock.GetUtcNow().AddMilliseconds(1500).ToUnixTimeMilliseconds();
        gateway.Request(Request("expired") with { ExpiresAtMs = expiresAt });
        gateway.List = () => delayedList.Task;

        var refreshing = owner.RefreshAsync();
        clock.Advance(TimeSpan.FromSeconds(3));
        var expired = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(expired.LocallyExpired);
        Assert.True(expired.NeedsRefresh);

        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, []));
        delayedList.SetResult(new(true, []));
        await refreshing;
        Assert.True(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);

        clock.Advance(TimeSpan.FromSeconds(1));
        var recovered = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("expired", recovered.Request.Status);
        Assert.False(recovered.NeedsRefresh);
        Assert.Equal(1, gateway.Reads);

        var lists = gateway.Lists;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(lists, gateway.Lists);
        Assert.Equal(1, gateway.Reads);
    }

    [Fact]
    public void UnsupportedList_StopsRetryingLocallyExpiredQuestionAndBoundsRetention()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            List = () => Task.FromResult(new GatewayQuestionList(false, [])),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        var expiresAt = clock.GetUtcNow().AddMilliseconds(1500).ToUnixTimeMilliseconds();
        gateway.Request(Request("expired") with { ExpiresAtMs = expiresAt });

        clock.Advance(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(1));
        var expired = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("expired", expired.Request.Status);
        Assert.True(expired.LocallyExpired);
        Assert.False(expired.NeedsRefresh);
        // The outcome was never read, so the panel must not present this as a final expiry.
        Assert.Equal(ChatQuestionCoordinator.ReadError, expired.Error);

        var lists = gateway.Lists;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(lists, gateway.Lists);
        Assert.Equal(0, gateway.Reads);

        // Once no recovery is possible, the local expiry counts toward the terminal history limit.
        for (var index = 2; index <= 4; index++)
            gateway.Request(Request($"request-{index}") with { Status = "answered", CreatedAtMs = index * 1000 });
        Assert.Equal(["request-2", "request-3", "request-4"],
            owner.Snapshot().Prompts.Select(prompt => prompt.Request.Id));
    }

    [Fact]
    public async Task UnsupportedList_StopsRetryingUnresolvedSubmission()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            List = () => Task.FromResult(new GatewayQuestionList(false, [])),
            Resolve = (_, _) => Task.FromException<string>(new TimeoutException()),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);

        clock.Advance(TimeSpan.FromSeconds(1));
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(prompt.NeedsRefresh);
        Assert.True(prompt.AwaitingResolution);
        Assert.Equal("An agent question could not be read. Open web chat to respond.", prompt.Error);

        var lists = gateway.Lists;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(lists, gateway.Lists);
        Assert.Equal(0, gateway.Reads);
    }

    [Fact]
    public async Task UnavailableSubmitReply_DoesNotReplaceKnownLiveAnswer()
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var submitting = owner.SubmitAsync("session-a", "main", "request-1", null);
        gateway.ResolveEvent("request-1", "answered");
        reply.SetException(new GatewayQuestionUnavailableException());
        await submitting;
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Theory]
    [InlineData("answered")]
    [InlineData("cancelled")]
    [InlineData("expired")]
    public async Task AlreadyTerminalSubmit_ReadsActualStatusWithoutResubmitting(string status)
    {
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new GatewayQuestionAlreadyTerminalException()),
            Get = id => Task.FromResult(Request(id) with { Status = status }),
        };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal(status, prompt.Request.Status);
        Assert.False(prompt.Submitting);
        Assert.False(prompt.NeedsRefresh);
        Assert.Null(prompt.Error);
        Assert.Equal(1, gateway.Reads);
        Assert.Equal(1, gateway.Resolutions);
    }

    [Fact]
    public async Task AlreadyTerminalSubmit_PendingCommitKeepsFenceThroughPollingAndReconnect()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new GatewayQuestionAlreadyTerminalException()),
            Get = id => Task.FromResult(Request(id)),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.True(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);
        Assert.False(Assert.Single(owner.Snapshot().Prompts).Submitting);
        Assert.DoesNotContain("not confirmed", Assert.Single(owner.Snapshot().Prompts).Error!);
        foreach (var seconds in new[] { 1, 2, 4 })
            clock.Advance(TimeSpan.FromSeconds(seconds));
        Assert.Equal(4, gateway.Reads);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(4, gateway.Reads);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(5, gateway.Reads);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(6, gateway.Reads);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        await owner.RefreshAsync();
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        gateway.Status(false);
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request()]));
        gateway.Status(true);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.True(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);
        Assert.Equal(1, gateway.Resolutions);
        gateway.ResolveEvent("request-1", "answered");
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.False(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);
        var reads = gateway.Reads;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(reads, gateway.Reads);
    }

    [Fact]
    public async Task AlreadyTerminalSubmit_FailedReadRetriesRecoveryOnly()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new GatewayQuestionAlreadyTerminalException()),
            Get = _ => Task.FromException<GatewayQuestionRequest>(new TimeoutException("private server content")),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.True(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);
        Assert.DoesNotContain("private", Assert.Single(owner.Snapshot().Prompts).Error!);
        gateway.Get = _ => Task.FromException<GatewayQuestionRequest>(new GatewayQuestionUnavailableException());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("unavailable", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.Equal(2, gateway.Reads);
        Assert.Equal(1, gateway.Resolutions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyTerminalSubmit_LiveResolutionWinsReplyAndRecoveryRaces(bool duringRecovery)
    {
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new TaskCompletionSource<GatewayQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway
        {
            Resolve = (_, _) => response.Task,
            Get = _ => { readStarted.SetResult(); return recovery.Task; },
        };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var sending = owner.SubmitAsync("session-a", "main", "request-1", null);
        if (duringRecovery)
        {
            response.SetException(new GatewayQuestionAlreadyTerminalException());
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        gateway.ResolveEvent("request-1", "answered");
        if (duringRecovery)
            recovery.SetResult(Request() with { Status = "cancelled" });
        else
            response.SetException(new GatewayQuestionAlreadyTerminalException());
        await sending;
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.Equal(duringRecovery ? 1 : 0, gateway.Reads);
        Assert.Equal(1, gateway.Resolutions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyTerminalSubmit_LateRecoveryIsFencedOnReconnectOrDispose(bool dispose)
    {
        var recovery = new TaskCompletionSource<GatewayQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new GatewayQuestionAlreadyTerminalException()),
            Get = _ => recovery.Task,
        };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var sending = owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(1, gateway.Reads);
        if (dispose)
            owner.Dispose();
        else
        {
            gateway.Status(false);
            gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request()]));
            gateway.Status(true);
        }
        recovery.SetResult(Request() with { Status = "cancelled" });
        await sending;
        if (dispose)
            Assert.Empty(owner.Snapshot().Prompts);
        else
        {
            var prompt = Assert.Single(owner.Snapshot().Prompts);
            Assert.Equal("pending", prompt.Request.Status);
            Assert.True(prompt.NeedsRefresh);
        }
        Assert.Equal(1, gateway.Resolutions);
    }

    [Fact]
    public async Task InvalidAnswerSubmit_AllowsCorrectionWithoutUnknownOutcomeOrRecovery()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new GatewayQuestionInvalidAnswerException()),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1",
            new Dictionary<string, string[]> { ["choice"] = ["win"] });
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("pending", prompt.Request.Status);
        Assert.False(prompt.Submitting);
        Assert.False(prompt.NeedsRefresh);
        Assert.Equal("Choose a valid answer for each question.", prompt.Error);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, gateway.Lists);
        Assert.Equal(0, gateway.Reads);
        gateway.Resolve = (_, _) => Task.FromResult("answered");
        await owner.SubmitAsync("session-a", "main", "request-1",
            new Dictionary<string, string[]> { ["choice"] = ["linux"] });
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.Equal("linux", Assert.Single(gateway.Sent!["choice"]));
        Assert.Equal(2, gateway.Resolutions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownTerminalEvent_IsNotOverwrittenByLateValidationOrAcknowledgement(bool invalid)
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var sending = owner.SubmitAsync("session-a", "main", "request-1", null);
        gateway.ResolveEvent("request-1", "answered");
        if (invalid)
            reply.SetException(new GatewayQuestionInvalidAnswerException());
        else
            reply.SetResult("cancelled");
        await sending;
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("answered", prompt.Request.Status);
        Assert.Null(prompt.Error);
        Assert.False(prompt.NeedsRefresh);
    }

    [Fact]
    public async Task LateUnavailableRecovery_CannotOverwriteLiveResolution()
    {
        var reply = new TaskCompletionSource<GatewayQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Get = _ => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var refreshing = owner.RefreshAsync();
        gateway.ResolveEvent("request-1", "answered");
        reply.SetException(new GatewayQuestionUnavailableException());
        await refreshing;
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }
    private static GatewayQuestionRequest Request(string id = "request-1", string session = "session-a") =>
        new(id, session, "main", "run", 1000, DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds(),
            "pending", [new("choice", "Platform", "Choose", [new("Windows", "win", null), new("Linux", "linux", null)],
                false, false, false, false, false, [], null, false)]);

    [Fact]
    public async Task PendingQuestion_AnswersByRpcAndWaitsForAcknowledgement()
    {
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Resolve = (_, _) => reply.Task;
        var sending = owner.SubmitAsync("session-a", "main", "request-1", new Dictionary<string, string[]> { ["choice"] = ["win"] });
        Assert.True(Assert.Single(owner.Snapshot().Prompts).Submitting);
        Assert.Equal("pending", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        reply.SetResult("answered");
        await sending;
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.Equal("win", gateway.Sent!["choice"][0]);
    }

    [Fact]
    public async Task SubmissionFailure_KeepsPromptAndShowsRecoverableError()
    {
        var gateway = new Gateway { Resolve = (_, _) => Task.FromException<string>(new TimeoutException()) };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("pending", prompt.Request.Status);
        Assert.False(prompt.Submitting);
        Assert.NotNull(prompt.Error);
    }

    [Fact]
    public async Task UnsentAnswer_CanBeSubmittedAgainWithoutWaitingForStatus()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new GatewayRequestNotSentException("not sent")),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        await owner.SubmitAsync("session-a", "main", "request-1", null);

        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("pending", prompt.Request.Status);
        Assert.False(prompt.Submitting);
        Assert.False(prompt.NeedsRefresh);
        Assert.False(prompt.AwaitingResolution);
        Assert.Equal("Could not submit your answer. Try again.", prompt.Error);
        var lists = gateway.Lists;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(lists, gateway.Lists);

        gateway.Resolve = (_, _) => Task.FromResult("cancelled");
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal("cancelled", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.Equal(2, gateway.Resolutions);
    }

    [Fact]
    public async Task LocalExpiry_DropsSubmitErrorThatNoLongerApplies()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new GatewayRequestNotSentException("not sent")),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500 });
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal("Could not submit your answer. Try again.", Assert.Single(owner.Snapshot().Prompts).Error);

        clock.Advance(TimeSpan.FromSeconds(2));
        var expired = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(expired.LocallyExpired);
        Assert.True(expired.NeedsRefresh);
        Assert.Null(expired.Error);
    }

    [Fact]
    public async Task LocalExpiry_KeepsUnconfirmedAnswerNoticeWhileReadsFail()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            Resolve = (_, _) => Task.FromException<string>(new TimeoutException()),
            List = () => Task.FromException<GatewayQuestionList>(new TimeoutException()),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request() with { ExpiresAtMs = 1500 });
        await owner.SubmitAsync("session-a", "main", "request-1", null);

        clock.Advance(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(2));
        var expired = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal(3, gateway.Lists);
        Assert.True(expired.AwaitingResolution);
        Assert.True(expired.LocallyExpired);
        Assert.Equal("The answer was not confirmed. Checking its status.", expired.Error);

        // A later pending read past the deadline still has not confirmed the answer.
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request() with { ExpiresAtMs = 1500 }]));
        clock.Advance(TimeSpan.FromSeconds(4));
        var overdue = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal(4, gateway.Lists);
        Assert.True(overdue.AwaitingResolution);
        Assert.True(overdue.NeedsRefresh);
        Assert.Equal("The answer was not confirmed. Checking its status.", overdue.Error);
    }

    [Fact]
    public void ReadErrors_MarkOnlyUnreadQuestionsAfterConsecutiveFailures()
    {
        var clock = new ManualTimeProvider();
        clock.Advance(TimeSpan.FromSeconds(3));
        var gateway = new Gateway { Get = _ => Task.FromException<GatewayQuestionRequest>(new TimeoutException()) };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request("unread"));
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request("overdue") with { ExpiresAtMs = 2000 }]));
        gateway.Status(false);
        gateway.Status(true);
        ChatQuestionPrompt Prompt(string id) => owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == id);

        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(3, gateway.Reads);
        Assert.Equal(ChatQuestionCoordinator.ReadError, Prompt("unread").Error);
        // The overdue question was read in every attempt, so the failure notice is not its own.
        Assert.True(Prompt("overdue").NeedsRefresh);
        Assert.Null(Prompt("overdue").Error);

        gateway.Get = id => Task.FromResult(Request(id));
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Null(Prompt("unread").Error);

        // A complete refresh resets the count, so one new failure does not show the notice.
        gateway.Get = _ => Task.FromException<GatewayQuestionRequest>(new TimeoutException());
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(5, gateway.Reads);
        Assert.True(Prompt("unread").NeedsRefresh);
        Assert.Null(Prompt("unread").Error);
    }

    [Fact]
    public async Task LocalExpiryDuringFailingRead_DoesNotDelayReadError()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request("held") with { ExpiresAtMs = 4000 });
        gateway.Request(Request("fetched"));
        var held = new TaskCompletionSource<GatewayQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<GatewayQuestionRequest> Read(string id, Task<GatewayQuestionRequest> unread) =>
            id == "fetched" ? Task.FromResult(Request(id) with { ExpiresAtMs = 0 }) : unread;
        gateway.Get = id => Read(id, Task.FromException<GatewayQuestionRequest>(new TimeoutException()));
        gateway.Status(false);
        gateway.Status(true);
        ChatQuestionPrompt Prompt(string id) => owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == id);

        clock.Advance(TimeSpan.FromSeconds(1));
        gateway.Get = id => Read(id, held.Task);
        clock.Advance(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(Prompt("held").LocallyExpired);
        Assert.Null(Prompt("held").Error);

        // The third read fails after the local deadline. Expiry is not a read, so the notice is due now.
        var refresh = owner.RefreshAsync();
        held.SetException(new TimeoutException());
        await refresh;
        Assert.Equal(6, gateway.Reads);
        Assert.True(Prompt("held").NeedsRefresh);
        Assert.Equal(ChatQuestionCoordinator.ReadError, Prompt("held").Error);
        Assert.True(Prompt("fetched").NeedsRefresh);
        Assert.Null(Prompt("fetched").Error);
    }

    [Fact]
    public void RepeatedReadFailures_ReplaceCheckingNoticeWithReadError()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request());
        gateway.List = () => Task.FromException<GatewayQuestionList>(new TimeoutException());
        gateway.Status(false);
        gateway.Status(true);

        clock.Advance(TimeSpan.FromSeconds(1));
        var checking = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(checking.NeedsRefresh);
        Assert.Null(checking.Error);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ChatQuestionCoordinator.ReadError, Assert.Single(owner.Snapshot().Prompts).Error);

        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request()]));
        clock.Advance(TimeSpan.FromSeconds(4));
        var recovered = Assert.Single(owner.Snapshot().Prompts);
        Assert.False(recovered.NeedsRefresh);
        Assert.Null(recovered.Error);
    }

    [Fact]
    public void UnreadQuestion_KeepsReadErrorThroughLocalExpiryAndStaysBounded()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        for (var index = 1; index <= 3; index++)
            gateway.Request(Request($"answered-{index}") with { Status = "answered", CreatedAtMs = index });
        gateway.Request(Request() with { ExpiresAtMs = 5000 });
        gateway.List = () => Task.FromResult(new GatewayQuestionList(false, []));
        gateway.Status(false);
        gateway.Status(true);
        ChatQuestionPrompt Unread() => owner.Snapshot().Prompts.Single(prompt => prompt.Request.Id == "request-1");
        Assert.Equal(ChatQuestionCoordinator.ReadError, Unread().Error);
        Assert.Equal(4, owner.Snapshot().Prompts.Count);

        // The user was sent to web chat and may have answered there, so this is not a confirmed expiry.
        clock.Advance(TimeSpan.FromSeconds(6));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("expired", Unread().Request.Status);
        Assert.False(Unread().NeedsRefresh);
        Assert.True(Unread().LocallyExpired);
        Assert.Equal(ChatQuestionCoordinator.ReadError, Unread().Error);
        // Polling stopped, so it is bounded history and the oldest entry is trimmed.
        Assert.Equal(["answered-2", "answered-3", "request-1"],
            owner.Snapshot().Prompts.Select(prompt => prompt.Request.Id));

        var lists = gateway.Lists;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(lists, gateway.Lists);
    }

    [Fact]
    public async Task PendingReadPastLocalDeadline_StaysUnconfirmedUntilGatewayExpiresIt()
    {
        var clock = new ManualTimeProvider();
        clock.Advance(TimeSpan.FromSeconds(3));
        var gateway = new Gateway
        {
            List = () => Task.FromResult(new GatewayQuestionList(true, [Request() with { ExpiresAtMs = 2000 }])),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        await owner.RefreshAsync();
        for (var index = 1; index <= 3; index++)
            gateway.Request(Request($"answered-{index}") with { Status = "answered", CreatedAtMs = 2000 + index });
        ChatQuestionPrompt? Overdue() => owner.Snapshot().Prompts.SingleOrDefault(prompt => prompt.Request.Id == "request-1");

        // Unconfirmed prompts do not count toward the terminal history limit.
        Assert.Equal("expired", Overdue()!.Request.Status);
        Assert.True(Overdue()!.LocallyExpired);
        Assert.True(Overdue()!.NeedsRefresh);
        Assert.Equal(4, owner.Snapshot().Prompts.Count);

        // The Gateway still reports it pending, so polling continues until its own timer expires it.
        var lists = gateway.Lists;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(lists + 1, gateway.Lists);
        Assert.True(Overdue()!.LocallyExpired);

        // Once the Gateway confirms expiry, the prompt is ordinary history and the oldest entry is trimmed.
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, []));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, gateway.Reads);
        Assert.Null(Overdue());
        Assert.Equal(3, owner.Snapshot().Prompts.Count);

        lists = gateway.Lists;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(lists, gateway.Lists);
    }

    [Fact]
    public async Task WrongConversationOrAgent_CannotRespond()
    {
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.SubmitAsync("session-b", "main", "request-1", null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.SubmitAsync("session-a", "other", "request-1", null));
        Assert.Equal(0, gateway.Resolutions);
    }

    [Fact]
    public async Task DuplicateClick_SendsExactlyOnce()
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var sending = owner.SubmitAsync("session-a", "main", "request-1", null);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(1, gateway.Resolutions);
        reply.SetResult("cancelled");
        await sending;
    }

    [Fact]
    public async Task DuplicateRequestAndRefresh_DoNotReleaseSubmissionFenceOrMutateAnswers()
    {
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => response.Task };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var answers = new Dictionary<string, string[]> { ["choice"] = ["win"] };
        var sending = owner.SubmitAsync("session-a", "main", "request-1", answers);
        answers["choice"][0] = "linux";
        gateway.Request(Request());
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request()]));
        await owner.RefreshAsync();
        Assert.True(Assert.Single(owner.Snapshot().Prompts).Submitting);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(1, gateway.Resolutions);
        Assert.Equal("win", gateway.Sent!["choice"][0]);
        response.SetResult("answered");
        await sending;
    }

    [Fact]
    public async Task ConcurrentLiveEvent_DoesNotDiscardUnrelatedRecoveredQuestion()
    {
        var response = new TaskCompletionSource<GatewayQuestionList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.List = () => response.Task;
        var refreshing = owner.RefreshAsync();
        gateway.Request(Request("live"));
        response.SetResult(new(true, [Request("recovered") with { CreatedAtMs = 2000 }]));
        await refreshing;
        Assert.Equal(new[] { "live", "recovered" }, owner.Snapshot().Prompts.Select(prompt => prompt.Request.Id));
    }

    [Fact]
    public async Task ReconnectAndUnconfirmedReply_RequireAuthoritativeRefreshBeforeRetry()
    {
        var response = new TaskCompletionSource<GatewayQuestionList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        gateway.Status(false);
        gateway.List = () => response.Task;
        gateway.Status(true);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(0, gateway.Resolutions);
        Assert.True(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);
        response.SetResult(new(true, [Request()]));
        await owner.RefreshAsync();
        gateway.Resolve = (_, _) => Task.FromException<string>(new TimeoutException());
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(1, gateway.Resolutions);
        Assert.True(Assert.Single(owner.Snapshot().Prompts).NeedsRefresh);
    }

    [Fact]
    public async Task RecoveredTerminalRecord_CannotBeResurrectedByRequestedEvent()
    {
        var gateway = new Gateway { List = () => Task.FromResult(new GatewayQuestionList(true,
            [Request() with { Status = "answered" }])) };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        await owner.RefreshAsync();
        gateway.Request(Request());
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public void ResolvedBeforeRequested_DoesNotResurrectPrompt()
    {
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.ResolveEvent("request-1", "answered");
        gateway.Request(Request());
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public async Task Reconnect_HydratesPendingQuestions_AndRejectsOldReply()
    {
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => response.Task };
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        var sending = owner.SubmitAsync("session-a", "main", "request-1", null);
        gateway.Status(false);
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [Request()]));
        gateway.Status(true);
        response.SetResult("cancelled");
        await sending;
        Assert.Equal("pending", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        Assert.False(Assert.Single(owner.Snapshot().Prompts).Submitting);
    }

    [Fact]
    public async Task LateList_CannotOverwriteLiveResolution()
    {
        var response = new TaskCompletionSource<GatewayQuestionList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request());
        gateway.List = () => response.Task;
        var refreshing = owner.RefreshAsync();
        gateway.ResolveEvent("request-1", "answered");
        response.SetResult(new(true, [Request()]));
        await refreshing;
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public async Task ExpiredRequest_DisablesSubmission()
    {
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.Request(Request() with { ExpiresAtMs = 2000 });
        Assert.Equal("expired", Assert.Single(owner.Snapshot().Prompts).Request.Status);
        await owner.SubmitAsync("session-a", "main", "request-1", null);
        Assert.Equal(0, gateway.Resolutions);
    }

    [Theory]
    [InlineData("answered")]
    [InlineData("unavailable")] // The Gateway drops resolved questions after a short grace period.
    public async Task LocallyExpiredQuestion_ReadsGatewayOutcomeWhileConnected(string outcome)
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway
        {
            Get = id => outcome == "answered"
                ? Task.FromResult(Request(id) with { Status = "answered" })
                : Task.FromException<GatewayQuestionRequest>(new GatewayQuestionUnavailableException()),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        await owner.RefreshAsync();
        gateway.Request(Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500 });

        clock.Advance(TimeSpan.FromSeconds(2));
        var expired = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(expired.LocallyExpired);
        Assert.Equal(0, gateway.Reads);

        clock.Advance(TimeSpan.FromSeconds(1));
        var recovered = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal(outcome, recovered.Request.Status);
        Assert.False(recovered.NeedsRefresh);
        Assert.False(recovered.LocallyExpired);
        Assert.Null(recovered.Error);
        Assert.Equal(1, gateway.Reads);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, gateway.Reads);
    }

    [Fact]
    public async Task LocallyExpiredSubmission_ReconnectRecoversGatewayAcceptedAnswer()
    {
        var clock = new ManualTimeProvider();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway
        {
            Resolve = (_, _) => reply.Task,
            List = () => Task.FromResult(new GatewayQuestionList(true, [])),
            Get = id => Task.FromResult(Request(id) with { ExpiresAtMs = 2000, Status = "answered" }),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request() with { ExpiresAtMs = 2000 });

        var submission = owner.SubmitAsync("session-a", "main", "request-1",
            new Dictionary<string, string[]> { ["choice"] = ["win"] });
        gateway.Status(false);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal("expired", Assert.Single(owner.Snapshot().Prompts).Request.Status);

        gateway.Status(true);
        await owner.RefreshAsync();

        var recovered = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("answered", recovered.Request.Status);
        Assert.False(recovered.NeedsRefresh);
        Assert.Equal(1, gateway.Reads);
        Assert.Equal(1, gateway.Resolutions);

        reply.SetResult("answered");
        await submission;
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public async Task LocallyExpiredInFlightSubmission_FailedReplyRecoversGatewayAnswerWhileConnected()
    {
        var clock = new ManualTimeProvider();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway
        {
            Resolve = (_, _) => reply.Task,
            Get = id => Task.FromResult(Request(id) with { Status = "answered" }),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        await owner.RefreshAsync();
        gateway.Request(Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500 });

        var submission = owner.SubmitAsync("session-a", "main", "request-1",
            new Dictionary<string, string[]> { ["choice"] = ["win"] });
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("expired", Assert.Single(owner.Snapshot().Prompts).Request.Status);

        // The Gateway accepted the answer, but its reply never arrived.
        reply.SetException(new TimeoutException());
        await submission;
        var unconfirmed = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("expired", unconfirmed.Request.Status);
        Assert.Equal("The answer was not confirmed. Checking its status.", unconfirmed.Error);
        Assert.Equal(0, gateway.Reads);
        // Local expiry armed the first recovery retry, which reads the Gateway one second later.
        clock.Advance(TimeSpan.FromSeconds(1));

        var recovered = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("answered", recovered.Request.Status);
        Assert.False(recovered.NeedsRefresh);
        Assert.False(recovered.LocallyExpired);
        Assert.Equal(1, gateway.Resolutions);
        Assert.Equal(1, gateway.Reads);
    }

    [Fact]
    public async Task LocallyExpiredInFlightSubmission_PendingReadCannotSendSecondAnswer()
    {
        var clock = new ManualTimeProvider();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        await owner.RefreshAsync();
        gateway.Request(Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500 });
        var answers = new Dictionary<string, string[]> { ["choice"] = ["win"] };

        var submission = owner.SubmitAsync("session-a", "main", "request-1", answers);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(Assert.Single(owner.Snapshot().Prompts).LocallyExpired);

        // After a local clock correction, the Gateway still reports the question as pending.
        var current = Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 600_000 };
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [current]));
        clock.Advance(TimeSpan.FromSeconds(1));
        var pending = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("pending", pending.Request.Status);
        Assert.True(pending.NeedsRefresh);

        var second = owner.SubmitAsync("session-a", "main", "request-1", answers);
        Assert.Equal(1, gateway.Resolutions);

        reply.SetResult("answered");
        await Task.WhenAll(submission, second);
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public async Task InFlightSubmission_ReadPastDeadlineKeepsAnswerFence()
    {
        var clock = new ManualTimeProvider();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        await owner.RefreshAsync();
        var request = Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500 };
        gateway.Request(request);
        var answers = new Dictionary<string, string[]> { ["choice"] = ["win"] };

        var submission = owner.SubmitAsync("session-a", "main", "request-1", answers);
        // The once-a-second expiry check runs before the deadline, so a read sees it first.
        clock.Advance(TimeSpan.FromSeconds(1.4));
        clock.Advance(TimeSpan.FromSeconds(0.2));
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [request]));
        await owner.RefreshAsync();
        var overdue = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(overdue.LocallyExpired);
        Assert.True(overdue.AwaitingResolution);

        var current = request with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 600_000 };
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [current]));
        await owner.RefreshAsync();
        var pending = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("pending", pending.Request.Status);
        Assert.True(pending.NeedsRefresh);

        var second = owner.SubmitAsync("session-a", "main", "request-1", answers);
        Assert.Equal(1, gateway.Resolutions);

        reply.SetResult("answered");
        await Task.WhenAll(submission, second);
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public async Task LocallyExpiredInFlightSubmission_ReconnectKeepsUnconfirmedNotice()
    {
        var clock = new ManualTimeProvider();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        await owner.RefreshAsync();
        gateway.Request(Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500 });

        var submission = owner.SubmitAsync("session-a", "main", "request-1",
            new Dictionary<string, string[]> { ["choice"] = ["win"] });
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(Assert.Single(owner.Snapshot().Prompts).Error);

        // The reconnect drops the reply, and reads keep failing past the read-error threshold.
        gateway.List = () => Task.FromException<GatewayQuestionList>(new TimeoutException());
        gateway.Status(false);
        gateway.Status(true);
        await owner.RefreshAsync();
        await owner.RefreshAsync();
        var prompt = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(prompt.NeedsRefresh);
        Assert.Equal("The answer was not confirmed. Checking its status.", prompt.Error);

        reply.SetResult("answered");
        await submission;
        Assert.Equal("expired", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocallyExpiredUnwrittenAnswer_CanBeSubmittedAfterPendingRead(bool invalidAnswer)
    {
        var clock = new ManualTimeProvider();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Resolve = (_, _) => reply.Task };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        await owner.RefreshAsync();
        gateway.Request(Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500 });
        var answers = new Dictionary<string, string[]> { ["choice"] = ["win"] };

        var submission = owner.SubmitAsync("session-a", "main", "request-1", answers);
        clock.Advance(TimeSpan.FromSeconds(2));
        reply.SetException(invalidAnswer
            ? new GatewayQuestionInvalidAnswerException()
            : new GatewayRequestNotSentException("not sent"));
        await submission;

        var current = Request() with { ExpiresAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() + 600_000 };
        gateway.List = () => Task.FromResult(new GatewayQuestionList(true, [current]));
        gateway.Resolve = (_, _) => Task.FromResult("answered");
        clock.Advance(TimeSpan.FromSeconds(1));
        var pending = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("pending", pending.Request.Status);
        Assert.False(pending.NeedsRefresh);

        await owner.SubmitAsync("session-a", "main", "request-1", answers);
        Assert.Equal(2, gateway.Resolutions);
        Assert.Equal("answered", Assert.Single(owner.Snapshot().Prompts).Request.Status);
    }

    [Fact]
    public async Task LocallyExpiredPrompts_ExceedingTerminalLimitRemainRecoverable()
    {
        var clock = new ManualTimeProvider();
        var ids = Enumerable.Range(1, 4).Select(index => $"request-{index}").ToArray();
        var gateway = new Gateway
        {
            List = () => Task.FromResult(new GatewayQuestionList(true, [])),
            Get = id => Task.FromResult(Request(id) with
            {
                ExpiresAtMs = 2000,
                Status = "answered",
                CreatedAtMs = 1000 + Array.IndexOf(ids, id),
            }),
        };
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        for (var index = 0; index < ids.Length; index++)
            gateway.Request(Request(ids[index]) with { ExpiresAtMs = 2000, CreatedAtMs = 1000 + index });

        gateway.Status(false);
        clock.Advance(TimeSpan.FromSeconds(3));
        var expired = owner.Snapshot().Prompts;
        Assert.Equal(ids.Length, expired.Count);
        Assert.All(expired, prompt =>
        {
            Assert.Equal("expired", prompt.Request.Status);
            Assert.True(prompt.NeedsRefresh);
        });

        gateway.Status(true);
        await owner.RefreshAsync();

        var prompts = owner.Snapshot().Prompts;
        Assert.Equal(3, prompts.Count);
        Assert.Equal(ids.Skip(1), prompts.Select(prompt => prompt.Request.Id));
        Assert.All(prompts, prompt => Assert.Equal("answered", prompt.Request.Status));
        Assert.Equal(ids.Length, gateway.Reads);
    }

    [Fact]
    public async Task GatewayResolution_AfterLocalExpiryClearsRecoveryStateAndTerminalRetentionIsBounded()
    {
        var clock = new ManualTimeProvider();
        var gateway = new Gateway();
        using var owner = new ChatQuestionCoordinator(gateway, clock);
        owner.Start();
        gateway.Request(Request("request-1") with { ExpiresAtMs = 2000, CreatedAtMs = 1000 });
        clock.Advance(TimeSpan.FromSeconds(3));

        var expired = Assert.Single(owner.Snapshot().Prompts);
        Assert.True(expired.LocallyExpired);
        Assert.True(expired.NeedsRefresh);

        gateway.ResolveEvent("request-1", "answered");
        gateway.Status(false);
        var resolved = Assert.Single(owner.Snapshot().Prompts);
        Assert.Equal("answered", resolved.Request.Status);
        Assert.False(resolved.LocallyExpired);
        Assert.False(resolved.NeedsRefresh);
        gateway.Status(true);
        await owner.RefreshAsync();

        for (var index = 2; index <= 5; index++)
            gateway.Request(Request($"request-{index}") with
            {
                Status = "answered",
                CreatedAtMs = index * 1000,
            });

        var prompts = owner.Snapshot().Prompts;
        Assert.Equal(["request-3", "request-4", "request-5"],
            prompts.Select(prompt => prompt.Request.Id));
    }

    [Fact]
    public async Task Disposal_FencesInFlightRefreshAndUnsubscribes()
    {
        var response = new TaskCompletionSource<GatewayQuestionList>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway();
        var owner = new ChatQuestionCoordinator(gateway);
        owner.Start();
        gateway.List = () => response.Task;
        var refreshing = owner.RefreshAsync();
        owner.Dispose();
        response.SetResult(new(true, [Request()]));
        await refreshing;
        gateway.Request(Request());
        Assert.Empty(owner.Snapshot().Prompts);
    }

    [Fact]
    public void Draft_UsesWireValuesAndValidatesAllQuestions()
    {
        var request = Request();
        var draft = new ChatQuestionDraft();
        draft.Selected.Add("win");
        var answers = draft.Answers(request.Questions[0]);
        Assert.Equal("win", Assert.Single(answers));
        ChatQuestionDraft.Validate(request, new Dictionary<string, string[]> { ["choice"] = answers });
        Assert.Throws<ArgumentException>(() => ChatQuestionDraft.Validate(request,
            new Dictionary<string, string[]> { ["choice"] = ["Windows"] }));
        Assert.Throws<ArgumentException>(() => ChatQuestionDraft.Validate(request,
            new Dictionary<string, string[]> { ["choice"] = ["win", "linux"] }));
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Draft_MultiselectFreeTextAndLines_PreserveOrder(string newline)
    {
        var question = Request().Questions[0] with { MultiSelect = true, AllowOther = true, AnswerAsLines = true };
        var draft = new ChatQuestionDraft { FreeText = $"custom{newline}second" };
        draft.Selected.Add("linux");
        draft.Selected.Add("win");
        Assert.Equal(new[] { "win", "linux", "custom", "second" }, draft.Answers(question));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void FormAndSecretDrafts_PreserveAnswerBytesAndRepeatedValues(bool secret, bool lines, bool form)
    {
        var request = GatewayQuestions.ParseRequest(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            id = "form", status = "pending", createdAtMs = 1000, expiresAtMs = 9999999999999,
            questions = new[]
            {
                new
                {
                    questionId = "value", question = "Value", presentation = form ? "form" : null, isSecret = secret,
                    multiSelect = true, isOther = true, answerFormat = lines ? "lines" : null,
                    options = new[] { new { label = "Padded", value = " value " }, new { label = "Plain", value = "value" } },
                },
            },
        }, new System.Text.Json.JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        }));
        var question = Assert.Single(request.Questions);
        var draft = new ChatQuestionDraft { FreeText = lines ? " value \r\nvalue\rvalue" : " value " };
        draft.Selected.UnionWith([" value ", "value"]);
        var answers = draft.Answers(question);
        Assert.Equal(lines
            ? new[] { " value ", "value", " value ", "value", "value" }
            : new[] { " value ", "value", " value " }, answers);
        ChatQuestionDraft.Validate(request, new Dictionary<string, string[]> { ["value"] = answers });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void FormAndSecretDrafts_AcceptNonemptyWhitespace(bool secret, bool form)
    {
        var request = GatewayQuestions.ParseRequest(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            id = "form", status = "pending", createdAtMs = 1000, expiresAtMs = 9999999999999,
            questions = new[] { new
            {
                questionId = "value", question = "Value", options = Array.Empty<object>(),
                presentation = form ? "form" : null, isSecret = secret, isOther = true,
            }},
        }, new System.Text.Json.JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        }));
        var draft = new ChatQuestionDraft { FreeText = " \t " };
        var answers = draft.Answers(Assert.Single(request.Questions));
        Assert.Equal(new[] { " \t " }, answers);
        ChatQuestionDraft.Validate(request, new Dictionary<string, string[]> { ["value"] = answers });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Draft_LinesDoNotSilentlyDropEmptyValuesOrAllowMultipleForSingleSelect(bool form, bool allowEmpty)
    {
        var request = Request();
        var question = request.Questions[0] with
        {
            Options = [], AllowOther = true, AnswerAsLines = true, MultiSelect = true,
            IsForm = form, AllowEmpty = allowEmpty,
        };
        request = request with { Questions = [question] };
        var draft = new ChatQuestionDraft { FreeText = "first\r\rsecond" };
        var answers = draft.Answers(question);
        Assert.Equal(new[] { "first", "", "second" }, answers);
        Assert.Throws<ArgumentException>(() => ChatQuestionDraft.Validate(request,
            new Dictionary<string, string[]> { ["choice"] = answers }));
        request = request with { Questions = [question with { MultiSelect = false }] };
        Assert.Throws<ArgumentException>(() => ChatQuestionDraft.Validate(request,
            new Dictionary<string, string[]> { ["choice"] = ["first", "second"] }));
    }

    [Fact]
    public void SecretFreeText_PreservesValueWhitespace()
    {
        var question = Request().Questions[0] with { IsSecret = true, AllowOther = true };
        var draft = new ChatQuestionDraft { FreeText = " leading-and-trailing " };
        Assert.Equal(" leading-and-trailing ", Assert.Single(draft.Answers(question)));
    }

    private sealed class Gateway : IChatQuestionGateway
    {
        private bool _connected = true;
        private int _connectedReads;
        // Runs at a numbered connection check, where a Gateway callback thread could interleave.
        internal Action<int>? ConnectedRead;
        public bool IsConnected
        {
            get
            {
                ConnectedRead?.Invoke(Interlocked.Increment(ref _connectedReads));
                return _connected;
            }
        }
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<GatewayQuestionEvent>? QuestionReceived;
        public event EventHandler? QuestionProtocolError;
        internal Func<Task<GatewayQuestionList>> List = () => Task.FromResult(new GatewayQuestionList(true, []));
        internal Func<string, IReadOnlyDictionary<string, string[]>?, Task<string>> Resolve =
            (_, answers) => Task.FromResult(answers is null ? "cancelled" : "answered");
        internal Func<string, Task<GatewayQuestionRequest>> Get = id =>
            Task.FromResult(ChatQuestionCoordinatorTests.Request(id) with { Status = "expired" });
        internal int Resolutions;
        internal int Reads;
        internal int Lists;
        internal IReadOnlyDictionary<string, string[]>? Sent;
        public Task<GatewayQuestionList> ListQuestionsAsync()
        {
            Lists++;
            return List();
        }
        public Task<GatewayQuestionRequest> GetQuestionAsync(string id)
        {
            Reads++;
            return Get(id);
        }
        public Task<string> ResolveQuestionAsync(string id, IReadOnlyDictionary<string, string[]>? answers)
        {
            Resolutions++;
            Sent = answers;
            return Resolve(id, answers);
        }
        internal void Request(GatewayQuestionRequest request) =>
            QuestionReceived?.Invoke(this, new(request.Id, request.Status, request));
        internal void ResolveEvent(string id, string status) => QuestionReceived?.Invoke(this, new(id, status));
        internal void ProtocolError() => QuestionProtocolError?.Invoke(this, EventArgs.Empty);
        internal void Status(bool connected)
        {
            _connected = connected;
            StatusChanged?.Invoke(this, connected ? ConnectionStatus.Connected : ConnectionStatus.Disconnected);
        }
    }
}
