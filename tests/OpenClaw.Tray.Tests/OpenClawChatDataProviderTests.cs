using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Telemetry;
using OpenClaw.TestSupport.Gateway;
using OpenClawTray.Chat;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.ExceptionServices;
using Xunit.Abstractions;

namespace OpenClaw.Tray.Tests;

[Collection("Chat telemetry")]
public class OpenClawChatDataProviderTests(ITestOutputHelper output)
{
    [Fact]
    public async Task AcceptedSendResultAfterReconnect_IsNotAbortedWhenConversationWasNotReset()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-after-reconnect",
            Status = "started"
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var send = provider.SendMessageReportingAcceptanceAsync(
            "main", "accepted message", gatewayIdempotencyKey: "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.RaiseStatus(ConnectionStatus.Connected);
            releaseSend.TrySetResult();

            Assert.True(await send);
            Assert.Empty(bridge.AbortedRunIds);
            Assert.Equal("draft-send-id", Assert.Single(bridge.SentIdempotencyKeys));
        }
        finally
        {
            releaseSend.TrySetResult();
            await send;
        }
    }

    [Fact]
    public async Task DraftSendWhileResponseActive_IsDeferredWithoutLocalQueueAdmission()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "active-run"));

        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "draft text",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Deferred, outcome);
        Assert.Empty(bridge.SentIdempotencyKeys);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Text == "draft text");
    }

    [Fact]
    public async Task DraftSendWithTerminalRunResult_IsAcceptedAsGatewayAdmission()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "failed-run",
            Status = "failed",
            Error = "The run failed after admission."
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Accepted, outcome);
        Assert.Equal("draft-send-id", Assert.Single(bridge.SentIdempotencyKeys));
        Assert.Contains(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.Status &&
                     entry.Text.Contains("The run failed after admission.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DraftSendWithUnknownStatus_IsIndeterminate()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "unknown-run",
            Status = "queued_v2"
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Indeterminate, outcome);
        Assert.Equal("draft-send-id", Assert.Single(bridge.SentIdempotencyKeys));
        Assert.Contains(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "accepted draft");
    }

    [Fact]
    public async Task DraftSendWithStaleCapturedSessionId_IsDeferredWithoutDispatch()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "current-session",
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);

        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "draft text",
            "key-from-old-session",
            CancellationToken.None,
            attachments: null,
            expectedSessionId: "old-session");

        Assert.Equal(ChatSendOutcome.Deferred, outcome);
        Assert.Empty(bridge.SentIdempotencyKeys);
        Assert.DoesNotContain(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == "draft text");
    }

    [Fact]
    public async Task DraftSendCapturedBeforeSessionIdentityArrives_IsDispatched()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "first-run", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var capturedSessionId = provider.GetSessionId("main");
        Assert.Null(capturedSessionId);
        // A just-materialized session gets its id from a sessions.list that can land
        // between the composer's capture and admission.
        bridge.RaiseSessions([new SessionInfo
        {
            Key = "main", IsMain = true, DisplayName = "Main session", Status = "active",
            SessionId = "materialized-session",
        }]);

        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "draft text",
            "draft-send-id",
            CancellationToken.None,
            attachments: null,
            expectedSessionId: capturedSessionId);

        Assert.Equal(ChatSendOutcome.Accepted, outcome);
        Assert.Equal("draft-send-id", Assert.Single(bridge.SentIdempotencyKeys));
        Assert.Equal("materialized-session", Assert.Single(bridge.SentSessionIds));
    }

    [Fact]
    public async Task DraftRetryCachedRejection_IsDefinitiveAndRemovesUnconfirmedBubble()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = (_, _, _) =>
            Interlocked.Increment(ref sendCount) == 1
                ? Task.FromException(new TimeoutException("No chat.send response arrived."))
                : Task.CompletedTask;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await LoadKnownSessionAsync(bridge, provider);
        var port = new ChatComposerRuntimePort(provider);

        var firstOutcome = await port.SendMessageAsync(
            "main",
            "rejected draft",
            [],
            CancellationToken.None,
            "draft-send-id",
            expectedSessionId: "session-1");
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            Status = "failed",
            Error = "Gateway rejected the retry.",
            Cached = true,
        });

        var retryOutcome = await port.SendMessageAsync(
            "main",
            "rejected draft",
            [],
            CancellationToken.None,
            "draft-send-id",
            expectedSessionId: "session-1");

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.Equal(ChatSendOutcome.DefinitivelyRejected, retryOutcome);
        Assert.Equal(new[] { "draft-send-id", "draft-send-id" }, bridge.SentIdempotencyKeys);
        Assert.DoesNotContain(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == "rejected draft");
        Assert.Contains(
            notifications,
            notification => notification.Kind == ChatProviderNotificationKind.Error &&
                            notification.Message?.Contains(
                                "Gateway rejected the retry.",
                                StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task DraftRetryAfterIndeterminateAdmission_ReusesTheRequestAndIdempotencyKey()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "pending-run",
            Status = "in_flight"
        });
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "in_flight",
            Cached = true
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await LoadKnownSessionAsync(bridge, provider);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        var afterFirstOutcome = snapshots[^1].Timelines["main"];
        var changedPayloadOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "edited draft",
            "different-draft-send-id");
        var secondOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.True(afterFirstOutcome.TurnActive);
        Assert.Equal(ChatSendOutcome.Deferred, changedPayloadOutcome);
        Assert.Equal(ChatSendOutcome.Accepted, secondOutcome);
        Assert.Equal(new[] { "draft-send-id", "draft-send-id" }, bridge.SentIdempotencyKeys);
        Assert.Single(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "accepted draft");
    }

    [Fact]
    public async Task DraftSendTimeout_RetryIsBlockedWhenInitialSessionIdentityWasUnknown()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sentSessionIds = new List<string?>();
        var sendCount = 0;
        bridge.SendBehavior = (_, _, sessionId) =>
        {
            sentSessionIds.Add(sessionId);
            return Interlocked.Increment(ref sendCount) == 1
                ? Task.FromException(new TimeoutException("No chat.send response arrived."))
                : Task.CompletedTask;
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "learned-session-id",
        });
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);
        var retryOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.Equal(ChatSendOutcome.Indeterminate, retryOutcome);
        Assert.Equal(new[] { "draft-send-id" }, bridge.SentIdempotencyKeys);
        Assert.Equal(new string?[] { null }, sentSessionIds);
    }

    [Fact]
    public async Task DraftSendTimeout_EndsPlaceholderTurnSoNonDraftSendIsNotDropped()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = (_, _, _) =>
            Interlocked.Increment(ref sendCount) == 1
                ? Task.FromException(new TimeoutException("No chat.send response arrived."))
                : Task.CompletedTask;
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "follow-up-run",
            Status = "started"
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        var afterTimeout = snapshots[^1].Timelines["main"];
        var followUpAccepted = await provider.SendMessageReportingAcceptanceAsync(
            "main",
            "non-draft follow-up");

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.False(afterTimeout.TurnActive);
        Assert.True(followUpAccepted);
        Assert.Equal(2, bridge.SentIdempotencyKeys.Count);
        Assert.Equal("draft-send-id", bridge.SentIdempotencyKeys[0]);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "accepted draft");
        Assert.Contains(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "non-draft follow-up");
    }

    [Fact]
    public async Task ForeignSameTextEcho_DoesNotDiscardUncertainRequestOrBlockDistinctDraft()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = (_, _, _) =>
            Interlocked.Increment(ref sendCount) == 1
                ? Task.FromException(new TimeoutException("No chat.send response arrived."))
                : Task.CompletedTask;
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "next-run",
            Status = "ok",
            Cached = true,
        });
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "ok",
            Cached = true,
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await LoadKnownSessionAsync(bridge, provider);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        var afterTimeout = snapshots[^1].Timelines["main"];
        Assert.False(afterTimeout.TurnActive);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = "accepted draft",
            RunId = "foreign-run",
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            OpenClawId = "foreign-user-message",
        });
        var nextOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "next draft",
            "next-draft-send-id");
        var retryOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.Equal(ChatSendOutcome.Accepted, nextOutcome);
        Assert.Equal(ChatSendOutcome.Accepted, retryOutcome);
        Assert.Equal(
            new[] { "draft-send-id", "next-draft-send-id", "draft-send-id" },
            bridge.SentIdempotencyKeys);
        var users = snapshots[^1].Timelines["main"].Entries
            .Where(entry => entry.Kind == ChatTimelineItemKind.User)
            .ToArray();
        Assert.Single(users, entry => entry.Text == "accepted draft");
        Assert.Single(users, entry => entry.Text == "next draft");
    }

    [Fact]
    public async Task UncertainDraftFallbackEchoAndHistoryReload_PreserveSameKeyRetryIdentity()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = (_, _, _) =>
            Interlocked.Increment(ref sendCount) == 1
                ? Task.FromException(new TimeoutException("No chat.send response arrived."))
                : Task.CompletedTask;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await LoadKnownSessionAsync(bridge, provider);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = "accepted draft",
            Ts = timestamp,
            OpenClawId = "confirmed-user-message",
        });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    State = "final",
                    Text = "accepted draft",
                    Ts = timestamp,
                    OpenClawId = "confirmed-user-message",
                },
            ],
        });
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "ok",
            Cached = true,
        });

        var retryOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.Equal(ChatSendOutcome.Accepted, retryOutcome);
        Assert.Equal(new[] { "draft-send-id", "draft-send-id" }, bridge.SentIdempotencyKeys);
        Assert.Single(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "accepted draft");
    }

    [Fact]
    public async Task DraftRetryAfterSessionIdentityChanges_DropsTheStaleUncertainFence()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sessionId = "session-before-reset";
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = sessionId,
        });
        var sentSessionIds = new List<string?>();
        bridge.SendBehavior = (_, _, sentSessionId) =>
        {
            sentSessionIds.Add(sentSessionId);
            return Task.CompletedTask;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "old-session-run",
            Status = "in_flight",
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        sessionId = "session-after-reset";
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "started",
        });
        const string replacementKey = "draft-send-after-reset";

        var retryOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            replacementKey);

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.Equal(ChatSendOutcome.Accepted, retryOutcome);
        Assert.Equal(new string?[] { "session-before-reset", "session-after-reset" }, sentSessionIds);
        Assert.Equal(
            new[] { "draft-send-id", replacementKey },
            bridge.SentIdempotencyKeys);
        Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == "accepted draft");
    }

    [Fact]
    public async Task DraftRetryAfterReconnect_ReconcilesLateEchoToExistingBubble()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = (_, _, _) =>
            Interlocked.Increment(ref sendCount) == 1
                ? Task.FromException(new TimeoutException("No chat.send response arrived."))
                : Task.CompletedTask;
        bridge.HistoryBehavior = sessionKey => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        var original = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == "accepted draft");
        var originalMeta = provider.GetEntryMetadata("main")[original.Id];

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.HistoryBehavior = sessionKey => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
            Messages = [],
        });
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "started",
        });

        var retryOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = "accepted draft",
            Ts = originalMeta.Timestamp!.Value.AddMinutes(1).ToUnixTimeMilliseconds(),
            OpenClawId = "late-user-message",
        });

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.Equal(ChatSendOutcome.Accepted, retryOutcome);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        var user = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == "accepted draft");
        var metadata = provider.GetEntryMetadata("main")[user.Id];
        Assert.Equal("late-user-message", metadata.GatewayMessageId);
        Assert.False(metadata.IsLocalQueuedSend);
    }

    [Fact]
    public async Task DraftRetryAcknowledgedAfterAnotherReconnect_RestoresEchoCorrelation()
    {
        var retryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref sendCount) == 1)
                throw new TimeoutException("No chat.send response arrived.");
            retryStarted.TrySetResult();
            await releaseRetry.Task;
        };
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        var original = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == "accepted draft");
        var originalMeta = provider.GetEntryMetadata("main")[original.Id];

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
            Messages = [],
        });
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "started",
        });

        var retry = provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => retryStarted.Task.IsCompleted);
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true, authoritative: true);
            releaseRetry.TrySetResult();
            var retryOutcome = await retry;
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                State = "final",
                Text = "accepted draft",
                Ts = originalMeta.Timestamp!.Value.AddMinutes(1).ToUnixTimeMilliseconds(),
                OpenClawId = "late-user-message",
            });

            Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
            Assert.Equal(ChatSendOutcome.Accepted, retryOutcome);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            var user = Assert.Single(
                snapshots[^1].Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "accepted draft");
            var metadata = provider.GetEntryMetadata("main")[user.Id];
            Assert.Equal("late-user-message", metadata.GatewayMessageId);
            Assert.False(metadata.IsLocalQueuedSend);
        }
        finally
        {
            releaseRetry.TrySetResult();
            await retry;
        }
    }

    [Fact]
    public async Task DraftRetry_RestoresLocalTurnAndQueuesFollowUp()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = (_, _, _) =>
            Interlocked.Increment(ref sendCount) == 1
                ? Task.FromException(new TimeoutException("No chat.send response arrived."))
                : Task.CompletedTask;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await LoadKnownSessionAsync(bridge, provider);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "retry-run",
            Status = "started",
        });
        var retryOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        _ = await provider.SendMessageReportingAcceptanceAsync("main", "follow-up");

        Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
        Assert.Equal(ChatSendOutcome.Accepted, retryOutcome);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Equal(new[] { "accepted draft", "accepted draft" }, bridge.SentMessages);
        Assert.Single(GetQueuedMessages(snapshots[^1], "main"),
            message => message.Text == "follow-up");
    }

    [Theory]
    [InlineData("ok", null)]
    [InlineData("failed", "The retried run failed.")]
    public async Task DraftRetryTerminalAcknowledgement_ClosesItsOwnRun(
        string status,
        string? error)
    {
        var retryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref sendCount) == 1)
                throw new TimeoutException("No chat.send response arrived.");
            retryStarted.TrySetResult();
            await releaseRetry.Task;
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await LoadKnownSessionAsync(bridge, provider);
        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "retry-run",
            Status = status,
            Error = error,
            Cached = true,
        });

        var retry = provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => retryStarted.Task.IsCompleted);
            bridge.RaiseAgent(MakeAgentEvent(
                "lifecycle",
                """{"phase":"start"}""",
                runId: "retry-run"));
            releaseRetry.TrySetResult();
            var retryOutcome = await retry;

            Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
            Assert.Equal(ChatSendOutcome.Accepted, retryOutcome);
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Single(
                snapshots[^1].Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "accepted draft");
        }
        finally
        {
            releaseRetry.TrySetResult();
            await retry;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectLateAcknowledgement_DoesNotSuppressResumedRun(
        bool resumeBeforeAcknowledgement)
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "resumed-run",
            Status = "started",
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var send = provider.SendMessageReportingAcceptanceAsync(
            "main",
            "accepted message",
            gatewayIdempotencyKey: "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.RaiseStatus(ConnectionStatus.Connected);
            if (resumeBeforeAcknowledgement)
            {
                bridge.RaiseAgent(MakeAgentEvent(
                    "lifecycle",
                    """{"phase":"start"}""",
                    runId: "resumed-run"));
            }

            releaseSend.TrySetResult();
            Assert.True(await send);

            if (!resumeBeforeAcknowledgement)
            {
                bridge.RaiseAgent(MakeAgentEvent(
                    "lifecycle",
                    """{"phase":"start"}""",
                    runId: "resumed-run"));
            }
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            bridge.RaiseAgent(MakeAgentEvent(
                "lifecycle",
                """{"phase":"end"}""",
                runId: "resumed-run"));

            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        }
        finally
        {
            releaseSend.TrySetResult();
            await send;
        }
    }

    [Fact]
    public async Task RetryTerminalFailure_DoesNotEndNewerRemoteTurn()
    {
        var retryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        var sendCount = 0;
        bridge.SendBehavior = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref sendCount) == 1)
                throw new TimeoutException("No chat.send response arrived.");
            retryStarted.TrySetResult();
            await releaseRetry.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "failed-retry",
            Status = "failed",
            Error = "The retried run failed."
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await LoadKnownSessionAsync(bridge, provider);

        var firstOutcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "newer remote prompt",
        });
        var retry = provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => retryStarted.Task.IsCompleted);
            releaseRetry.TrySetResult();

            Assert.Equal(ChatSendOutcome.Indeterminate, firstOutcome);
            Assert.Equal(ChatSendOutcome.Accepted, await retry);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(snapshots[^1].Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "newer remote prompt");
            Assert.Equal(new[] { "draft-send-id", "draft-send-id" }, bridge.SentIdempotencyKeys);
        }
        finally
        {
            releaseRetry.TrySetResult();
            await retry;
        }
    }

    [Fact]
    public async Task DraftSendWithAcceptedRunIdAndNoStatus_IsAccepted()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "accepted-run" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Accepted, outcome);
        Assert.Equal("draft-send-id", Assert.Single(bridge.SentIdempotencyKeys));
    }

    [Fact]
    public async Task DraftSendWithCachedInFlight_IsAccepted()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "in_flight",
            Cached = true
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Accepted, outcome);
        Assert.Equal("draft-send-id", Assert.Single(bridge.SentIdempotencyKeys));
    }

    [Fact]
    public async Task DraftSendWithCachedSuccess_EndsLocalTurn()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "cached-run",
            Status = "ok",
            Cached = true
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var snapshotCountBeforeSend = snapshots.Count;
        var outcome = await provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");

        Assert.Equal(ChatSendOutcome.Accepted, outcome);
        Assert.True(snapshots.Count >= snapshotCountBeforeSend + 2);
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Text == "accepted draft");
    }

    [Fact]
    public async Task CachedSuccessDoesNotEndNewerUserTurnBeforeLifecycleStart()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "cached-run",
            Status = "ok",
            Cached = true
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var send = provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "newer remote prompt"
            });
            await WaitForConditionAsync(() => snapshots[^1].Timelines["main"].Entries.Any(
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "newer remote prompt"));
            releaseSend.TrySetResult();

            Assert.Equal(ChatSendOutcome.Accepted, await send);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(snapshots[^1].Timelines["main"].Entries,
                entry => entry.Text == "newer remote prompt");
        }
        finally
        {
            releaseSend.TrySetResult();
            await send;
        }
    }

    [Fact]
    public async Task DraftInFlightWithoutCacheAfterDisconnect_RemainsIndeterminate()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "pending-run",
            Status = "in_flight"
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var send = provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            releaseSend.TrySetResult();

            Assert.Equal(ChatSendOutcome.Indeterminate, await send);
            Assert.Equal("draft-send-id", Assert.Single(bridge.SentIdempotencyKeys));
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(snapshots[^1].Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "accepted draft");
        }
        finally
        {
            releaseSend.TrySetResult();
            await send;
        }
    }

    [Fact]
    public async Task TerminalFailureDoesNotEndNewerUserTurnBeforeLifecycleStart()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "failed-run",
            Status = "failed",
            Error = "The run failed after admission."
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var send = provider.SendDraftMessageReportingOutcomeAsync(
            "main",
            "accepted draft",
            "draft-send-id");
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "newer remote prompt"
            });
            await WaitForConditionAsync(() => snapshots[^1].Timelines["main"].Entries.Any(
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "newer remote prompt"));
            releaseSend.TrySetResult();

            Assert.Equal(ChatSendOutcome.Accepted, await send);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(snapshots[^1].Timelines["main"].Entries,
                entry => entry.Text == "newer remote prompt");
        }
        finally
        {
            releaseSend.TrySetResult();
            await send;
        }
    }

    [Fact]
    public async Task ResetInvalidatedAcceptedSend_IsNotReportedAsAccepted()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "pre-reset-run",
            Status = "started"
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var send = provider.SendMessageReportingAcceptanceAsync("main", "before reset");
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main"
            });
            releaseSend.TrySetResult();

            Assert.False(await send);
            Assert.Contains("pre-reset-run", bridge.AbortedRunIds);
        }
        finally
        {
            releaseSend.TrySetResult();
            await send;
        }
    }

    [Fact]
    public async Task StaleAcceptedSendResult_DoesNotMutateNewConnectionTimeline()
    {
        var staleSendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (message, _, _) =>
        {
            if (message == "stale accepted")
            {
                staleSendStarted.TrySetResult();
                await releaseStaleSend.Task;
            }
            bridge.SendResults.Enqueue(new ChatSendResult
            {
                RunId = message == "stale accepted" ? "old-run" : "new-run",
                Status = "started"
            });
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var staleSend = provider.SendMessageReportingAcceptanceAsync("main", "stale accepted");
        try
        {
            await WaitForConditionAsync(() => staleSendStarted.Task.IsCompleted);
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.RaiseStatus(ConnectionStatus.Connected);

            await provider.SendMessageAsync("main", "current turn");
            var beforeStaleAcknowledgment = snapshots[^1].Timelines["main"];
            Assert.True(beforeStaleAcknowledgment.TurnActive);

            releaseStaleSend.TrySetResult();
            Assert.True(await staleSend);

            Assert.Equal(beforeStaleAcknowledgment, snapshots[^1].Timelines["main"]);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);

            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
            bridge.RaiseChat(AssistantDelta("Current response", "new-run"));
            Assert.Contains(snapshots[^1].Timelines["main"].Entries,
                entry => entry.Text == "Current response");
        }
        finally
        {
            releaseStaleSend.TrySetResult();
            await staleSend;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefinitelyNotSentResultRemainsNotAcceptedAcrossReconnect(
        bool reconnectBeforeResult)
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (message, _, _) =>
        {
            if (message != "queued not sent")
                return;
            sendStarted.TrySetResult();
            await releaseSend.Task;
            if (reconnectBeforeResult)
            {
                bridge.RaiseStatus(ConnectionStatus.Disconnected);
                bridge.RaiseStatus(ConnectionStatus.Connected);
            }
            throw new GatewayRequestNotSentException(
                "Gateway connection changed before chat.send could be sent.");
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "prior-run",
            Status = "started"
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "prior");
        bridge.RaiseAgent(MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "prior-run"));
        await provider.SendMessageAsync("main", "queued not sent");
        Assert.Equal(
            ChatQueuedMessageSendState.Queued,
            Assert.Single(GetQueuedMessages(snapshots[^1], "main")).SendState);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            RunId = "prior-run",
            Role = "assistant",
            State = "final",
            Text = "prior response",
        });
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            releaseSend.TrySetResult();
            await WaitForConditionAsync(() =>
                GetQueuedMessages(snapshots[^1], "main").SingleOrDefault() is
                {
                    SendState: ChatQueuedMessageSendState.Failed,
                    ErrorText: "Gateway connection changed before chat.send could be sent."
                });
            if (!reconnectBeforeResult)
            {
                bridge.RaiseStatus(ConnectionStatus.Disconnected);
                bridge.RaiseStatus(ConnectionStatus.Connected);
            }

            var failed = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
            Assert.Equal(ChatQueuedMessageSendState.Failed, failed.SendState);
            Assert.Equal(
                "Gateway connection changed before chat.send could be sent.",
                failed.ErrorText);
        }
        finally
        {
            releaseSend.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreambleBeforeAcknowledgment_FollowsItsUserAndCannotReopenACompletedRun(
        bool useDraftIdempotencyKey)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var acknowledgment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.SendBehavior = (_, _, _) => acknowledgment.Task;
        var send = provider.SendMessageReportingAcceptanceAsync(
            "main",
            "Check the digits",
            gatewayIdempotencyKey: useDraftIdempotencyKey ? "draft-send-id" : null);
        var run = Assert.Single(bridge.SentIdempotencyKeys)!;
        AgentEventInfo Progress(string runId) => MakeAgentEvent("item",
            """{"kind":"preamble","phase":"end","itemId":"p","progressText":"Checking the equation."}""", runId: runId);
        try
        {
            bridge.SendResults.Enqueue(new ChatSendResult { RunId = run, Status = "started" });
            bridge.RaiseAgent(Progress("foreign"));
            Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, entry => entry.Text == "Checking the equation.");
            bridge.RaiseAgent(Progress(run));
            Assert.Equal(["Check the digits", "Checking the equation."],
                snapshots[^1].Timelines["main"].Entries.Select(entry => entry.Text));
        }
        finally
        {
            acknowledgment.TrySetResult();
            await send;
        }
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: run));
        bridge.RaiseChat(new ChatMessageInfo { SessionKey = "main", RunId = run, Role = "assistant", State = "final" });
        var completed = snapshots[^1].Timelines["main"];
        bridge.RaiseAgent(Progress(run));
        Assert.Equal(completed, snapshots[^1].Timelines["main"]);
        Assert.False(completed.TurnActive);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new"));
        bridge.RaiseAgent(Progress("foreign"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, entry => entry.Text == "Checking the equation.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleSessionHint_RequiresAnIndependentHistoryObservation(bool confirmsTerminal)
    {
        var session = MainSession();
        session.SessionId = "session";
        var (bridge, provider, snapshots, _) = CreateProvider([session]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.IsConnected = true;
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([session]);
        var reads = 0;
        bridge.HistoryBehavior = _ =>
        {
            reads++;
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                sessionId = "session", messages = Array.Empty<object>(),
                sessionInfo = new { sessionId = "session", lastRunId = "r",
                    hasActiveRun = !confirmsTerminal, status = confirmsTerminal ? "done" : "running" },
            }));
            return Task.FromResult(ParseHistoryPayload(json.RootElement));
        };
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
        bridge.RaiseChat(AssistantDelta("Partial", "r"));
        var before = reads;
        var idle = new SessionInfo { Key = "main", SessionId = "session", Status = "done",
            HasActiveRun = false, LastRunId = "r" };
        bridge.RaiseSessions([idle], hasAuthoritativeUsage: false);
        Assert.Equal(before, reads);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        bridge.RaiseSessions([idle]);
        Assert.True(reads > before);
        Assert.Equal(!confirmsTerminal, snapshots[^1].Timelines["main"].TurnActive);
    }

    public enum ExternalDmCompletion
    {
        Ordinary,
        AssistantAlreadyIdle,
        HistoryArrivesBeforeAssistant,
        HistoryReplyHasNoRunId,
        RetainedCancelledInput,
    }

    [Theory]
    [InlineData(ExternalDmCompletion.Ordinary)]
    [InlineData(ExternalDmCompletion.AssistantAlreadyIdle)]
    [InlineData(ExternalDmCompletion.HistoryArrivesBeforeAssistant)]
    [InlineData(ExternalDmCompletion.HistoryReplyHasNoRunId)]
    [InlineData(ExternalDmCompletion.RetainedCancelledInput)]
    public async Task ExternalDmSavedReply_SettlesFromIdleHistoryWithoutDuplicatingReply(ExternalDmCompletion scenario)
    {
        await using var replay = new ExternalDmReplay();
        await replay.ConnectAsync();
        replay.EmitFirstPrompt();
        var omitHistoryRunId = scenario == ExternalDmCompletion.HistoryReplyHasNoRunId;
        if (scenario == ExternalDmCompletion.HistoryArrivesBeforeAssistant || omitHistoryRunId)
        {
            replay.RespondWithHistory(running: true, omitHistoryReplyRunId: omitHistoryRunId);
            await replay.Provider.LoadHistoryAsync("main", force: true);
            Assert.Single(replay.Timeline.Entries, row => row.Kind == ChatTimelineItemKind.Assistant);
        }
        replay.EmitReply(alreadyIdle: scenario == ExternalDmCompletion.AssistantAlreadyIdle);
        Assert.True(replay.Timeline.TurnActive);

        replay.RespondWithHistory(
            pendingState: scenario == ExternalDmCompletion.RetainedCancelledInput ? "cancelled" : null,
            omitHistoryReplyRunId: omitHistoryRunId);
        var reads = replay.HistoryReads;
        replay.ReportIdle();

        Assert.Equal(reads + 1, replay.HistoryReads);
        Assert.Null(ChatRunProgressProjection.Project(replay.Timeline));
        Assert.Equal(["External prompt", "Delivered reply"], replay.Timeline.Entries.Select(row => row.Text));
    }

    public enum ExternalDmRecoveryGuard
    {
        StillRunning,
        WrongPhysicalSession,
        WrongRun,
        NewerPromptDuringRead,
        QueuedInput,
        PartialPendingPage,
    }

    [Theory]
    [InlineData(ExternalDmRecoveryGuard.StillRunning)]
    [InlineData(ExternalDmRecoveryGuard.WrongPhysicalSession)]
    [InlineData(ExternalDmRecoveryGuard.WrongRun)]
    [InlineData(ExternalDmRecoveryGuard.NewerPromptDuringRead)]
    [InlineData(ExternalDmRecoveryGuard.QueuedInput)]
    [InlineData(ExternalDmRecoveryGuard.PartialPendingPage)]
    public async Task ExternalDmSavedReply_KeepsUnconfirmedOrNewWorkActive(ExternalDmRecoveryGuard guard)
    {
        var queued = guard == ExternalDmRecoveryGuard.QueuedInput;
        await using var replay = new ExternalDmReplay(queued);
        await replay.ConnectAsync();
        replay.EmitFirstPrompt();
        if (queued)
            replay.EmitNextPrompt();
        replay.EmitReply();
        if (queued)
            Assert.Equal("Responding", ChatRunProgressProjection.Project(replay.Timeline)?.Label);

        replay.RespondWithHistory(
            running: guard == ExternalDmRecoveryGuard.StillRunning,
            historySessionId: guard == ExternalDmRecoveryGuard.WrongPhysicalSession ? "other-session" : "physical-session",
            historyRunId: guard == ExternalDmRecoveryGuard.WrongRun ? "other-run" : "external-run",
            pendingState: queued ? "queued" : guard == ExternalDmRecoveryGuard.PartialPendingPage ? "cancelled" : null,
            pendingTotal: guard == ExternalDmRecoveryGuard.PartialPendingPage ? 2 : null,
            beforeResponse: guard == ExternalDmRecoveryGuard.NewerPromptDuringRead ? replay.EmitNextPrompt : null);
        replay.ReportIdle();

        Assert.Equal(1, replay.HistoryReads);
        if (guard == ExternalDmRecoveryGuard.WrongPhysicalSession)
            Assert.Equal("physical-session", replay.Provider.GetSessionId("main"));
        Assert.True(replay.Timeline.TurnActive);
        if (queued)
            Assert.Equal("Working", ChatRunProgressProjection.Project(replay.Timeline)?.Label);
        string[] transcript = guard switch
        {
            ExternalDmRecoveryGuard.QueuedInput => ["External prompt", "New external prompt", "Delivered reply"],
            ExternalDmRecoveryGuard.NewerPromptDuringRead => ["External prompt", "Delivered reply", "New external prompt"],
            _ => ["External prompt", "Delivered reply"],
        };
        Assert.Equal(transcript, replay.Timeline.Entries.Select(row => row.Text));
    }

    private sealed class ExternalDmReplay : IAsyncDisposable
    {
        private readonly OpenClaw.TestSupport.TempDirectory _identity = new();
        private readonly OpenClawGatewayClient _client;
        private readonly FakeBridge _bridge;
        private readonly SessionInfo _session = new() { Key = "main", IsMain = true, SessionId = "physical-session" };
        private readonly List<ChatDataSnapshot> _snapshots;
        private readonly object _prompt = Message("user", "External prompt", "prompt", 1);
        private readonly object _nextPrompt;
        private readonly object _reply;
        private readonly bool _promptBeforeReply;

        internal ExternalDmReplay(bool promptBeforeReply = false)
        {
            _promptBeforeReply = promptBeforeReply;
            _nextPrompt = Message("user", "New external prompt", "prompt-2", promptBeforeReply ? 2 : 3);
            _reply = Message("assistant", "Delivered reply", "reply", promptBeforeReply ? 3 : 2, "external-run");
            (_bridge, Provider, _snapshots, _) = CreateProvider([_session]);
            _client = new OpenClawGatewayClient("ws://127.0.0.1:1", "test-token", identityPath: _identity.Path);
            _client.ChatMessageReceived += (_, message) => _bridge.RaiseChat(message);
        }

        internal OpenClawChatDataProvider Provider { get; }
        internal ChatTimelineState Timeline => _snapshots[^1].Timelines["main"];
        internal int HistoryReads { get; private set; }

        internal async Task ConnectAsync()
        {
            await Provider.LoadAsync();
            _bridge.IsConnected = true;
            _bridge.RaiseStatus(ConnectionStatus.Connected);
            _bridge.RaiseSessions([_session]);
        }

        internal void EmitFirstPrompt()
        {
            EmitTranscript(_prompt, "queued");
            EmitTranscript(_prompt, "running");
        }

        internal void EmitNextPrompt() => EmitTranscript(_nextPrompt, "queued");

        internal void EmitReply(bool alreadyIdle = false) =>
            EmitTranscript(_reply, alreadyIdle ? "done" : "running", "external-run");

        internal void RespondWithHistory(bool running = false, string historySessionId = "physical-session",
            string historyRunId = "external-run", string? pendingState = null, int? pendingTotal = null,
            bool omitHistoryReplyRunId = false, Action? beforeResponse = null)
        {
            _bridge.HistoryBehavior = _ =>
            {
                HistoryReads++;
                beforeResponse?.Invoke();
                object[] pending = pendingState is null ? [] : [new { id = "input-2", runId = "next-run", state = pendingState }];
                var queuedCount = pendingState == "queued" ? 1 : 0;
                object pendingInputs = pendingTotal is { } legacyTotal
                    ? new { total = legacyTotal, queuedCount, items = pending }
                    : new { total = pending.Length, queuedCount, items = pending, hasQueuedInput = queuedCount > 0 };
                var reply = omitHistoryReplyRunId ? Message("assistant", "Delivered reply", "reply", 2) : _reply;
                return Task.FromResult(ParseHistoryPayload(JsonSerializer.SerializeToElement(new
                {
                    sessionId = historySessionId,
                    messages = _promptBeforeReply ? new[] { _prompt, _nextPrompt, reply } : new[] { _prompt, reply },
                    pendingInputs,
                    sessionInfo = new { sessionId = historySessionId, lastRunId = historyRunId,
                        hasActiveRun = running, status = running ? "running" : "done" },
                })));
            };
        }

        internal void ReportIdle() => _bridge.RaiseSessions([new SessionInfo
        {
            Key = "main", SessionId = "physical-session", Status = "done", HasActiveRun = false, LastRunId = "external-run",
        }]);

        private void EmitTranscript(object message, string status, string? runId = null)
        {
            var process = typeof(OpenClawGatewayClient).GetMethod(
                "ProcessMessage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            process.Invoke(_client, [JsonSerializer.Serialize(new { type = "event", @event = "session.message", payload = new
            {
                sessionKey = "main", sessionId = "physical-session", status, hasActiveRun = status != "done", runId, message,
            } })]);
        }

        private static object Message(string role, string content, string id, int seq, string? runId = null) =>
            new { role, content, timestamp = 1714600000000L + seq * 5000L, __openclaw = new { id, seq, runId } };

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            _client.Dispose();
            _identity.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageLessTerminalBeforeAcknowledgment_MustMatchThePendingSend(
        bool useDraftIdempotencyKey)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var acknowledgment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.SendBehavior = (_, _, _) => acknowledgment.Task;
        var send = provider.SendMessageReportingAcceptanceAsync(
            "main",
            "Pending question",
            gatewayIdempotencyKey: useDraftIdempotencyKey ? "draft-send-id" : null);
        try
        {
            var run = Assert.Single(bridge.SentIdempotencyKeys)!;
            bridge.SendResults.Enqueue(new ChatSendResult { RunId = run, Status = "started" });
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "foreign", Role = "assistant", State = "final",
            });
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = run, Role = "assistant", State = "final",
            });
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        }
        finally
        {
            acknowledgment.TrySetResult();
            await send;
        }
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageLessFinal_LateReplyRepairsContentWithoutRepeatingCompletion(bool newerTurn)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
        bridge.RaiseChat(AssistantDelta("Partial", "r"));
        var originalId = Assert.Single(snapshots[^1].Timelines["main"].Entries).Id;
        bridge.RaiseChat(new ChatMessageInfo { SessionKey = "main", RunId = "r", Role = "assistant", State = "final" });
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        if (newerTurn)
        {
            bridge.RaiseChat(new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "Next question" });
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new"));
            bridge.RaiseChat(AssistantDelta("Current response", "new"));
        }
        var final = new ChatMessageInfo
        {
            SessionKey = "main", RunId = "r", Role = "assistant", State = "final", Text = "Completed answer",
            Presentation = new(RunId: "r"),
        };
        bridge.RaiseChat(final);
        var timeline = snapshots[^1].Timelines["main"];
        var repaired = Assert.Single(timeline.Entries, entry => entry.Text == "Completed answer");
        if (!newerTurn)
            Assert.Equal(originalId, repaired.Id);
        else
            Assert.Contains(timeline.Entries, entry => entry.Text == "Current response" && entry.IsStreaming);
        Assert.Equal("Completed answer", repaired.Text);
        Assert.False(repaired.IsStreaming);
        Assert.Equal(newerTurn, timeline.TurnActive);
        bridge.RaiseChat(final);
        Assert.Equal(timeline, snapshots[^1].Timelines["main"]);
        Assert.Empty(notifications);
    }

    [Fact]
    public async Task YieldedTerminal_StopsParentWithoutDeclaringChildrenComplete()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "parent"));
        bridge.RaiseSessions([new SessionInfo { Key = "main", HasActiveRun = false,
            HasActiveSubagentRun = true, LastRunId = "parent", Status = "done" }]);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "parent", Role = "assistant", State = "final", Yielded = true,
        });
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        Assert.True(Assert.Single(snapshots[^1].Threads).WaitingForSubagents);
        Assert.Empty(notifications);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "announcement"));
        bridge.RaiseChat(AssistantDelta("Children finished", "announcement"));
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task HandoffWait_UsesProducerOrPersistedHistoryStartTimestamp(
        bool fromHistory, bool hasStartTimestamp)
    {
        var ended = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var yielded = ended.AddMinutes(-1).ToUnixTimeMilliseconds();
        var preparation = yielded - 30_000;
        var parent = new SessionInfo
        {
            Key = "main", IsMain = true, HasActiveRun = false, HasActiveSubagentRun = true,
            Status = "done", StartedAt = ended.AddMinutes(-3).UtcDateTime,
            EndedAt = ended.ToUnixTimeMilliseconds(),
        };
        var child = new SessionInfo
        {
            Key = "agent:main:subagent:proof", ParentSessionKey = "main", Classification = "subagent",
            DisplayName = "Prove the change", HasActiveRun = true, Status = "running",
            StartedAt = ended.AddMinutes(-2).UtcDateTime,
            CreatedAt = ended.AddMinutes(-5).ToUnixTimeMilliseconds(),
        };
        var finishedBeforeStart = new SessionInfo
        {
            Key = "agent:main:subagent:early", ParentSessionKey = "main", Classification = "subagent",
            DisplayName = "Finished during tool preparation", Status = "done",
            EndedAt = yielded - 1,
        };
        var finishedAfterStart = new SessionInfo
        {
            Key = "agent:main:subagent:current", ParentSessionKey = "main", Classification = "subagent",
            DisplayName = "Finished after the handoff started", Status = "done",
            StartedAt = ended.AddMinutes(-1).UtcDateTime, EndedAt = yielded + 1,
            CreatedAt = ended.AddMinutes(-6).ToUnixTimeMilliseconds(),
        };
        var paused = new SessionInfo
        {
            Key = "agent:main:subagent:paused", ParentSessionKey = "main", Classification = "subagent",
            DisplayName = "Paused", Status = "done", SubagentRunState = "paused",
            StartedAt = ended.AddMinutes(-8).UtcDateTime, EndedAt = ended.AddMinutes(-7).ToUnixTimeMilliseconds(),
        };
        var background = new SessionInfo
        {
            Key = "agent:main:subagent:background", ParentSessionKey = "main", Classification = "subagent",
            DisplayName = "Background", Status = "done", SubagentRunState = "paused", BackgroundProcessCount = 1,
            StartedAt = ended.AddMinutes(-8).UtcDateTime, EndedAt = ended.AddMinutes(-7).ToUnixTimeMilliseconds(),
        };
        var (bridge, provider, snapshots, _) = CreateProvider(
            [parent, child, finishedBeforeStart, finishedAfterStart, paused, background]);
        await using var lifetime = provider;
        if (fromHistory)
        {
            var historyTimestamp = hasStartTimestamp ? $"\"timestamp\":{yielded}," : string.Empty;
            using var json = JsonDocument.Parse($$$"""
                {"messages":[
                  {"role":"assistant",{{{historyTimestamp}}}"__openclaw":{"runId":"parent"},"content":[
                    {"type":"toolCall","id":"yield","name":"sessions_yield","arguments":{}}
                  ]},
                  {"role":"toolResult","toolCallId":"yield","toolName":"sessions_yield",
                    "timestamp":{{{yielded + 1}}},"__openclaw":{"runId":"parent"},
                    "details":{"status":"yielded","acknowledgment":"Waiting for proof"}}
                ]}
                """);
            var history = ParseHistoryPayload(json.RootElement);
            bridge.HistoryBehavior = _ => Task.FromResult(history);
            await provider.LoadAsync();
            await provider.LoadHistoryAsync("main");
        }
        else
        {
            await provider.LoadAsync();
            void Emit(string stream, string data, long timestamp)
            {
                var message = MakeAgentEvent(stream, data, runId: "parent");
                message.Ts = timestamp;
                bridge.RaiseAgent(message);
            }
            Emit("lifecycle", """{"phase":"start"}""", ended.AddMinutes(-3).ToUnixTimeMilliseconds());
            Emit("tool", """{"phase":"input_delta","name":"sessions_yield","toolCallId":"yield","args":{}}""", preparation);
            Emit("tool", """{"phase":"start","name":"sessions_yield","toolCallId":"yield","args":{}}""",
                hasStartTimestamp ? yielded : 0);
            Emit("tool", """{"phase":"start","name":"sessions_yield","toolCallId":"yield","args":{}}""",
                hasStartTimestamp ? yielded + 500 : 0);
            Emit("tool", """
                {"phase":"result","name":"sessions_yield","toolCallId":"yield",
                 "result":{"details":{"status":"yielded","acknowledgment":"Waiting for proof"}}}
                """, yielded + 1);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "parent", Role = "assistant", State = "final", Yielded = true,
                Ts = ended.ToUnixTimeMilliseconds(),
                ContentParts = hasStartTimestamp
                    ? [
                        new()
                        {
                            Kind = ChatMessageContentPartKind.Tool,
                            Tool = new ChatToolContentInfo
                            {
                                Kind = ChatToolContentKind.Call,
                                CallId = "yield",
                                ToolName = "sessions_yield",
                            },
                        },
                    ]
                    : [],
            });
            bridge.RaiseSessions([parent, child, finishedBeforeStart, finishedAfterStart, paused, background]);
        }

        var snapshot = snapshots[^1];
        var timeline = snapshot.Timelines["main"];
        var projectedWait = ChatSubagentPresentation.ProjectWait(
            snapshot.Threads.Single(thread => thread.Id == "main"), timeline, snapshot.Threads,
            provider.GetEntryMetadata("main"));
        if (!hasStartTimestamp)
        {
            Assert.Null(projectedWait);
            var startFacts = Assert.Single(provider.GetEntryMetadata("main").Values);
            Assert.Null(startFacts.HandoffStartTimestampMs);
            Assert.False(startFacts.HandoffStartFromProducer);
        }
        else
        {
            var wait = Assert.IsType<ChatSubagentWaitPresentation>(projectedWait);
            Assert.Equal(yielded, wait.HandoffStartTimestampMs);
            Assert.Equal(ended, wait.WaitStartedAt);
            Assert.Equal("parent", wait.RunId);
            Assert.Equal("Paused", ChatSubagentPresentation.ClassifyHandoffChild(
                wait.Sessions.Single(session => session.Id == paused.Key)).ToString());
            Assert.Equal("Background", ChatSubagentPresentation.ClassifyHandoffChild(
                wait.Sessions.Single(session => session.Id == background.Key)).ToString());
            Assert.Contains(wait.Sessions, session => session.Id == "agent:main:subagent:current");
            Assert.Contains(wait.Sessions, session => session.Id == "agent:main:subagent:proof");
            var startFacts = Assert.Single(provider.GetEntryMetadata("main").Values,
                facts => facts.HandoffStartTimestampMs == yielded);
            Assert.Equal(!fromHistory, startFacts.HandoffStartFromProducer);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(fromHistory ? yielded : preparation).ToLocalTime(),
                startFacts.Timestamp);
            Assert.Equal(ended.AddMinutes(-6).ToUnixTimeMilliseconds(),
                snapshot.Threads.Single(thread => thread.Id == "agent:main:subagent:current").SessionCreatedAtMs);
        }

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "resumed"));
        Assert.Null(ChatSubagentPresentation.ProjectWait(snapshot.Threads.Single(thread => thread.Id == "main"),
            snapshots[^1].Timelines["main"], snapshot.Threads, provider.GetEntryMetadata("main")));
    }

    [Fact]
    public async Task HandoffWait_TranscriptTimingOverridesLiveChatToolTimestamp()
    {
        var ended = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var transcriptYield = ended.AddMinutes(-2).ToUnixTimeMilliseconds();
        var liveChatYield = ended.AddSeconds(-50).ToUnixTimeMilliseconds();
        var parent = new SessionInfo
        {
            Key = "main", IsMain = true, HasActiveRun = false, HasActiveSubagentRun = true,
            Status = "done", StartedAt = ended.AddMinutes(-3).UtcDateTime,
            EndedAt = ended.ToUnixTimeMilliseconds(), LastRunId = "parent",
        };
        var child = new SessionInfo
        {
            Key = "agent:main:subagent:proof", ParentSessionKey = "main", Classification = "subagent",
            DisplayName = "Prove the change", HasActiveRun = true, Status = "running",
            StartedAt = ended.AddMinutes(-2).UtcDateTime,
        };
        var (bridge, provider, snapshots, _) = CreateProvider([parent, child]);
        await using var lifetime = provider;
        await provider.LoadAsync();

        void Emit(string stream, string data, long timestamp = 0)
        {
            var message = MakeAgentEvent(stream, data, runId: "parent");
            message.Ts = timestamp;
            bridge.RaiseAgent(message);
        }

        Emit("lifecycle", """{"phase":"start"}""", ended.AddMinutes(-3).ToUnixTimeMilliseconds());
        Emit("tool", """{"phase":"start","name":"sessions_yield","toolCallId":"yield","args":{}}""");
        Emit("tool", """
            {"phase":"result","name":"sessions_yield","toolCallId":"yield",
             "result":{"details":{"status":"yielded","acknowledgment":"Waiting for proof"}}}
            """);

        Assert.Null(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartTimestampMs);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "parent", Role = "assistant", State = "final", Yielded = true,
            Ts = liveChatYield, IsTranscriptSnapshot = false,
            ContentParts =
            [
                new()
                {
                    Kind = ChatMessageContentPartKind.Tool,
                    Tool = new ChatToolContentInfo
                    {
                        Kind = ChatToolContentKind.Call,
                        CallId = "yield",
                        ToolName = "sessions_yield",
                    },
                },
            ],
        });

        var before = Assert.IsType<ChatSubagentWaitPresentation>(ChatSubagentPresentation.ProjectWait(
            snapshots[^1].Threads.Single(thread => thread.Id == "main"),
            snapshots[^1].Timelines["main"], snapshots[^1].Threads, provider.GetEntryMetadata("main")));
        Assert.Equal(liveChatYield, before.HandoffStartTimestampMs);
        Assert.True(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromProducer);
        Assert.False(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromTranscript);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "parent", Role = "assistant", State = "final", Yielded = true,
            Ts = transcriptYield, IsTranscriptSnapshot = true,
            ContentParts =
            [
                new()
                {
                    Kind = ChatMessageContentPartKind.Tool,
                    Tool = new ChatToolContentInfo
                    {
                        Kind = ChatToolContentKind.Call,
                        CallId = "yield",
                        ToolName = "sessions_yield",
                    },
                },
            ],
        });

        var sessionMessageSnapshot = snapshots[^1];
        var sessionMessageWait = Assert.IsType<ChatSubagentWaitPresentation>(ChatSubagentPresentation.ProjectWait(
            sessionMessageSnapshot.Threads.Single(thread => thread.Id == "main"),
            sessionMessageSnapshot.Timelines["main"], sessionMessageSnapshot.Threads,
            provider.GetEntryMetadata("main")));
        Assert.Equal(transcriptYield, sessionMessageWait.HandoffStartTimestampMs);
        Assert.True(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromTranscript);

        using var json = JsonDocument.Parse($$$"""
            {"messages":[
              {"role":"assistant","timestamp":{{{transcriptYield}}},"__openclaw":{"runId":"parent"},"content":[
                {"type":"toolCall","id":"yield","name":"sessions_yield","arguments":{}}
              ]},
              {"role":"toolResult","toolCallId":"yield","toolName":"sessions_yield",
                "timestamp":{{{transcriptYield + 1}}},"__openclaw":{"runId":"parent"},
                "details":{"status":"yielded","acknowledgment":"Waiting for proof"}}
            ]}
            """);
        var history = ParseHistoryPayload(json.RootElement);
        bridge.HistoryBehavior = _ => Task.FromResult(history);
        await provider.LoadHistoryAsync("main", force: true, authoritative: true);

        var afterSnapshot = snapshots[^1];
        var after = Assert.IsType<ChatSubagentWaitPresentation>(ChatSubagentPresentation.ProjectWait(
            afterSnapshot.Threads.Single(thread => thread.Id == "main"),
            afterSnapshot.Timelines["main"], afterSnapshot.Threads, provider.GetEntryMetadata("main")));
        Assert.Equal(transcriptYield, after.HandoffStartTimestampMs);
        Assert.True(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromProducer);
        Assert.True(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromTranscript);
        Assert.Equal(before.WaitStartedAt, after.WaitStartedAt);
        Assert.Equal(before.Sessions.Select(session => session.Id), after.Sessions.Select(session => session.Id));
    }

    [Fact]
    public async Task HandoffWait_TranscriptTimingKeepsChildrenCompletedDuringToolPreparationVisible()
    {
        var ended = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var historyYield = ended.AddMinutes(-2).ToUnixTimeMilliseconds();
        var liveYield = ended.AddMinutes(-1).ToUnixTimeMilliseconds();
        var parent = new SessionInfo
        {
            Key = "main", IsMain = true, HasActiveRun = false, HasActiveSubagentRun = true,
            Status = "done", StartedAt = ended.AddMinutes(-3).UtcDateTime,
            EndedAt = ended.ToUnixTimeMilliseconds(), LastRunId = "parent",
        };
        var completedDuringPreparation = new SessionInfo
        {
            Key = "agent:main:subagent:early", ParentSessionKey = "main", Classification = "subagent",
            Status = "done", StartedAt = ended.AddMinutes(-2).UtcDateTime,
            EndedAt = ended.AddSeconds(-90).ToUnixTimeMilliseconds(),
        };
        var (bridge, provider, snapshots, _) = CreateProvider([parent, completedDuringPreparation]);
        await using var lifetime = provider;
        using var json = JsonDocument.Parse($$$"""
            {"messages":[
              {"role":"assistant","timestamp":{{{historyYield}}},"__openclaw":{"runId":"parent"},"content":[
                {"type":"toolCall","id":"yield","name":"sessions_yield","arguments":{}}
              ]},
              {"role":"toolResult","toolCallId":"yield","toolName":"sessions_yield",
                "timestamp":{{{historyYield + 1}}},"__openclaw":{"runId":"parent"},
                "details":{"status":"yielded","acknowledgment":"Waiting"}}
            ]}
            """);
        var history = ParseHistoryPayload(json.RootElement);
        bridge.HistoryBehavior = _ => Task.FromResult(history);
        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");

        var before = Assert.IsType<ChatSubagentWaitPresentation>(ChatSubagentPresentation.ProjectWait(
            snapshots[^1].Threads.Single(thread => thread.Id == "main"),
            snapshots[^1].Timelines["main"], snapshots[^1].Threads, provider.GetEntryMetadata("main")));
        Assert.Contains(before.Sessions, child => child.Id == completedDuringPreparation.Key);
        Assert.False(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromProducer);

        void EmitStart(long timestamp)
        {
            var message = MakeAgentEvent("tool",
                """{"phase":"start","name":"sessions_yield","toolCallId":"yield","args":{}}""",
                runId: "parent");
            message.Ts = timestamp;
            bridge.RaiseAgent(message);
        }

        EmitStart(liveYield);
        EmitStart(liveYield + 500);

        var after = Assert.IsType<ChatSubagentWaitPresentation>(ChatSubagentPresentation.ProjectWait(
            snapshots[^1].Threads.Single(thread => thread.Id == "main"),
            snapshots[^1].Timelines["main"], snapshots[^1].Threads, provider.GetEntryMetadata("main")));
        Assert.Equal(historyYield, after.HandoffStartTimestampMs);
        Assert.Contains(after.Sessions, child => child.Id == completedDuringPreparation.Key);
        Assert.True(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromProducer);
        Assert.True(Assert.Single(provider.GetEntryMetadata("main").Values).HandoffStartFromTranscript);
    }

    [Theory]
    [InlineData("final", false)]
    [InlineData("final", true)]
    [InlineData("error", false)]
    [InlineData("error", true)]
    [InlineData("aborted", false)]
    [InlineData("aborted", true)]
    public async Task WireTerminal_SettlesWithoutRequiringVisibleContent(string state, bool hasContent)
    {
        using var identity = new OpenClaw.TestSupport.TempDirectory();
        using var client = new OpenClawGatewayClient("ws://127.0.0.1:1", "fixture-token", identityPath: identity.Path);
        var (bridge, provider, snapshots, notifications) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        client.ChatMessageReceived += (_, message) => bridge.RaiseChat(message);
        var process = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        void Send(object payload) => process.Invoke(client,
            [JsonSerializer.Serialize(new { type = "event", @event = "chat", payload })]);
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
        Send(new { sessionKey = "main", runId = "r", state = "delta", seq = 1, deltaText = "Partial",
            message = new { role = "assistant", content = "Partial" } });
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        var terminal = new Dictionary<string, object?>
        {
            ["sessionKey"] = "main", ["runId"] = "r", ["state"] = state, ["seq"] = 2,
        };
        if (state == "error")
            terminal["errorMessage"] = "Fixture failure";
        if (hasContent)
            terminal["message"] = new { role = "assistant", content = "Complete" };
        Send(terminal);
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, entry => entry.IsStreaming);
        if (state == "error")
            Assert.Contains(snapshots[^1].Timelines["main"].Entries, entry => entry.Text == "Fixture failure");
        var notificationCount = notifications.Count;
        Send(terminal);
        Assert.Equal(notificationCount, notifications.Count);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new"));
        bridge.RaiseChat(AssistantDelta("New run", "new"));
        var newer = snapshots[^1].Timelines["main"];
        Send(terminal);
        Assert.Equal(newer, snapshots[^1].Timelines["main"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalDisplayOverride_RetiresPreviewWithoutErasingSavedReply(bool empty)
    {
        using var identity = new OpenClaw.TestSupport.TempDirectory();
        using var client = new OpenClawGatewayClient("ws://127.0.0.1:1", "fixture-token", identityPath: identity.Path);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        client.ChatMessageReceived += (_, message) => bridge.RaiseChat(message);
        var process = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
        bridge.RaiseChat(AssistantDelta("Retired preview", "r"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "r", Role = "assistant", Text = "Saved answer",
            OpenClawId = "saved", IsTranscriptSnapshot = true,
            Presentation = new(RunId: "r", MessageId: "saved", Phase: "final_answer"),
        });
        process.Invoke(client, [JsonSerializer.Serialize(new
        {
            type = "event", @event = "chat",
            payload = new { sessionKey = "main", runId = "r", state = "final", seq = 3,
                message = new { role = "assistant",
                    content = new[] { new { type = "text", text = "Retired preview" } },
                    openclawDisplayContent = empty ? [] : new[] { new { type = "text", text = "Visible tail" } } } },
        })]);
        var timeline = snapshots[^1].Timelines["main"];
        Assert.False(timeline.TurnActive);
        Assert.Equal(empty ? ["Saved answer"] : ["Saved answer", "Visible tail"],
            timeline.Entries.Where(entry => entry.Kind == ChatTimelineItemKind.Assistant).Select(entry => entry.Text));
        Assert.DoesNotContain(timeline.Entries, entry => entry.IsStreaming);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("aborted")]
    public async Task ConfirmedFailure_LateFinalCannotBecomeSuccessfulOrOverwritePartial(string state)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
        bridge.RaiseChat(AssistantDelta("Partial", "r"));
        bridge.RaiseChat(new ChatMessageInfo { SessionKey = "main", RunId = "r", Role = "assistant", State = state });
        var terminal = snapshots[^1].Timelines["main"];
        notifications.Clear();
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "r", Role = "assistant", State = "final", Text = "Late success",
        });
        Assert.Equal(terminal, snapshots[^1].Timelines["main"]);
        Assert.Empty(notifications);
    }

    private static ChatHistoryInfo RecoveryHistory(bool truncated, string text, string messageId = "result-message",
        string callId = "call", string runId = "r")
    {
        using var json = JsonDocument.Parse($$$"""
            {"sessionId":"session","messages":[
              {"role":"assistant","__openclaw":{"id":"input-message","runId":"r"},
               "content":[{"type":"toolCall","id":"call","name":"read_file","arguments":{"path":"file.txt"}}]},
              {"role":"toolResult","toolCallId":{{{JsonSerializer.Serialize(callId)}}},"toolName":"read_file",
               "__openclaw":{"id":{{{JsonSerializer.Serialize(messageId)}}},"runId":{{{JsonSerializer.Serialize(runId)}}},
                 "truncated":{{{(truncated ? "true" : "false")}}},"reason":"display-cap"},
               "content":{{{JsonSerializer.Serialize(text)}}}}
            ]}
            """);
        return ParseHistoryPayload(json.RootElement);
    }

    private static async Task<ChatToolOutputRequest> PrepareRecovery(
        FakeBridge bridge, OpenClawChatDataProvider provider)
    {
        bridge.HistoryBehavior = _ => Task.FromResult(RecoveryHistory(true, "Bounded preview"));
        bridge.ToolDetailsProfileState = new(1, true);
        bridge.IsConnected = true;
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadHistoryAsync("main", force: true);
        var snapshot = await provider.LoadAsync();
        var tool = Assert.Single(snapshot.Timelines["main"].Entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal("result-message", tool.ToolResultReference!.MessageId);
        Assert.Equal("session", tool.ToolResultReference.SessionId);
        Assert.True(tool.ToolResultReference.IsTruncated);
        Assert.Empty(bridge.MessageReads);
        return new("main", snapshot.TimelineGenerations!.GetValueOrDefault("main"),
            snapshot.HistoryRevisions!.GetValueOrDefault("main"), 1, tool.Id, "r", "call", "session", "result-message",
            bridge.ToolDetailsProfileState);
    }

    [Theory]
    [InlineData(false, ChatToolOutputStatus.Loaded)]
    [InlineData(true, ChatToolOutputStatus.Limited)]
    public async Task ToolRecovery_UsesResultLocatorAndPreservesServerLimit(bool truncated, ChatToolOutputStatus status)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            var full = new string('x', 9000) + " FULL RESULT TAIL";
            bridge.MessageReadBehavior = _ => Task.FromResult(new ChatMessageReadResult(ChatMessageReadStatus.Available,
                RecoveryHistory(truncated, full).Messages.Last()));
            var result = await provider.LoadToolOutputAsync(request, CancellationToken.None);
            Assert.Equal(status, result.Status);
            Assert.EndsWith("FULL RESULT TAIL", result.Output);
            Assert.Equal(("main", "session", "result-message", OpenClawChatDataProvider.MaxEntryTextBytes, 1L),
                Assert.Single(bridge.MessageReads));
            Assert.Equal("Bounded preview", (await provider.LoadAsync()).Timelines["main"].Entries
                .Single(entry => entry.Kind == ChatTimelineItemKind.ToolCall).ToolOutput);
        }
    }

    [Fact]
    public async Task ToolRecovery_LiveStructuredResultRetainsLoadedSessionIdentity()
    {
        using var identity = new OpenClaw.TestSupport.TempDirectory();
        using var client = new OpenClawGatewayClient("ws://127.0.0.1:1", "test-token", identityPath: identity.Path);
        var (bridge, provider, _, _) = CreateProvider([MainSession()],
            toolMetaCachePath: identity.Combine("tool-metadata.json"),
            attachmentMetaCachePath: identity.Combine("attachment-metadata.json"),
            lastChatStatePath: identity.Combine("last-state.json"));
        client.ChatMessageReceived += (_, message) => bridge.RaiseChat(message);
        var processMessage = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        void Send(string message) => processMessage.Invoke(client,
            ["""{"type":"event","event":"chat","payload":{"sessionKey":"main","runId":"r","state":"delta","message":""" + message + "}}"]);
        await using (provider)
        {
            bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
                { SessionKey = "main", SessionId = "session" });
            bridge.ToolDetailsProfileState = new(1, true);
            bridge.IsConnected = true;
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
            Send("""
                {"role":"assistant","content":[{"type":"toolCall","id":"call","name":"read_file","arguments":{"path":"file.txt"}}]}
                """);
            Send("""
                {"role":"toolResult","toolCallId":"call","toolName":"read_file",
                 "__openclaw":{"id":"result-message","runId":"r","truncated":true,"reason":"display-cap"},
                 "content":[{"type":"text","text":"Live bounded preview"}]}
                """);
            var snapshot = await provider.LoadAsync();
            var tool = Assert.Single(snapshot.Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.ToolCall);
            Assert.Equal("session", tool.ToolResultReference!.SessionId);
            Assert.Equal("result-message", tool.ToolResultReference.MessageId);
            var request = new ChatToolOutputRequest("main", snapshot.TimelineGenerations!.GetValueOrDefault("main"),
                snapshot.HistoryRevisions!.GetValueOrDefault("main"), 1, tool.Id, "r", "call",
                tool.ToolResultReference.SessionId!, tool.ToolResultReference.MessageId!, bridge.ToolDetailsProfileState);
            bridge.MessageReadBehavior = _ => Task.FromResult(new ChatMessageReadResult(ChatMessageReadStatus.Available,
                RecoveryHistory(false, "Recovered live output").Messages.Last()));
            var result = await provider.LoadToolOutputAsync(request, CancellationToken.None);
            Assert.Equal(ChatToolOutputStatus.Loaded, result.Status);
            Assert.Equal("Recovered live output", result.Output);
            Assert.Equal(("main", "session", "result-message", OpenClawChatDataProvider.MaxEntryTextBytes, 1L),
                Assert.Single(bridge.MessageReads));
        }
    }

    [Theory]
    [InlineData(ChatMessageReadStatus.Unsupported, ChatToolOutputStatus.Unsupported)]
    [InlineData(ChatMessageReadStatus.NotFound, ChatToolOutputStatus.NotFound)]
    [InlineData(ChatMessageReadStatus.NotVisible, ChatToolOutputStatus.NotVisible)]
    [InlineData(ChatMessageReadStatus.Oversized, ChatToolOutputStatus.Oversized)]
    public async Task ToolRecovery_UnavailableIsNeverSuccessfulPreview(
        ChatMessageReadStatus response, ChatToolOutputStatus expected)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            bridge.MessageReadBehavior = _ => Task.FromResult(new ChatMessageReadResult(response));
            var result = await provider.LoadToolOutputAsync(request, CancellationToken.None);
            Assert.Equal(expected, result.Status);
            Assert.Null(result.Output);
        }
    }

    [Fact]
    public async Task ToolRecovery_LocalUtf8LimitIsNotReportedAsComplete()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            bridge.MessageReadBehavior = _ => Task.FromResult(new ChatMessageReadResult(ChatMessageReadStatus.Available,
                RecoveryHistory(false, new string('\u754c', 100000)).Messages.Last()));
            var result = await provider.LoadToolOutputAsync(request, CancellationToken.None);
            Assert.Equal(ChatToolOutputStatus.Limited, result.Status);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.Output!) <= OpenClawChatDataProvider.MaxEntryTextBytes);
        }
    }

    [Theory]
    [InlineData("result")]
    [InlineData("entry")]
    [InlineData("run")]
    [InlineData("call")]
    [InlineData("session")]
    [InlineData("generation")]
    [InlineData("history")]
    public async Task ToolRecovery_InvalidLocatorCannotSend(string changed)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            request = changed switch
            {
                "result" => request with { ResultMessageId = "input-message" },
                "entry" => request with { EntryId = "other" },
                "run" => request with { RunId = "other" },
                "call" => request with { ToolCallId = "other" },
                "session" => request with { SessionId = "other" },
                "generation" => request with { TimelineGeneration = request.TimelineGeneration + 1 },
                _ => request with { HistoryRevision = request.HistoryRevision + 1 },
            };
            Assert.Equal(ChatToolOutputStatus.Stale, (await provider.LoadToolOutputAsync(request, CancellationToken.None)).Status);
            Assert.Empty(bridge.MessageReads);
        }
    }

    [Theory]
    [InlineData("message")]
    [InlineData("call")]
    [InlineData("run")]
    [InlineData("role")]
    [InlineData("duplicates")]
    [InlineData("outcome")]
    public async Task ToolRecovery_RejectsDifferentCompletedResult(string mismatch)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            var message = RecoveryHistory(false, "Wrong result", mismatch == "message" ? "other" : "result-message",
                mismatch == "call" ? "other" : "call", mismatch == "run" ? "other" : "r").Messages.Last();
            if (mismatch == "role")
                message.Role = "user";
            if (mismatch == "duplicates")
                message.ToolContent = [message.ToolContent[0], message.ToolContent[0]];
            if (mismatch == "outcome")
                message.ToolContent[0].IsError = true;
            bridge.MessageReadBehavior = _ => Task.FromResult(new ChatMessageReadResult(ChatMessageReadStatus.Available, message));
            var result = await provider.LoadToolOutputAsync(request, CancellationToken.None);
            Assert.Equal(ChatToolOutputStatus.Mismatched, result.Status);
            Assert.Null(result.Output);
        }
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("history")]
    [InlineData("reset")]
    [InlineData("session")]
    public async Task ToolRecovery_ScopeChangeRejectsPendingAndFutureReads(string change)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            var completion = new TaskCompletionSource<ChatMessageReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observed = default;
            bridge.MessageReadBehavior = token => { observed = token; return completion.Task; };
            var pending = provider.LoadToolOutputAsync(request, CancellationToken.None);
            switch (change)
            {
                case "connection":
                    bridge.ChatMessageReadConnectionEpoch = 2;
                    bridge.RaiseStatus(ConnectionStatus.Disconnected);
                    break;
                case "history":
                    await provider.LoadHistoryAsync("main", force: true, authoritative: true);
                    break;
                case "reset":
                    await provider.ExecuteLifecycleCommandAsync("main", ChatLifecycleCommandKind.Reset);
                    break;
                case "session":
                    var replacement = MainSession();
                    replacement.SessionId = "replacement";
                    bridge.RaiseSessions([replacement]);
                    break;
            }
            Assert.True(observed.IsCancellationRequested);
            completion.SetResult(new(ChatMessageReadStatus.Available, RecoveryHistory(false, "Stale result").Messages.Last()));
            Assert.Equal(ChatToolOutputStatus.Stale, (await pending).Status);
            Assert.Equal(ChatToolOutputStatus.Stale, (await provider.LoadToolOutputAsync(request, CancellationToken.None)).Status);
            Assert.Single(bridge.MessageReads);
        }
    }

    [Fact]
    public async Task ToolRecovery_ProfileRevalidationRetiresPendingReadEvenWhenAvailabilityReturns()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            var response = new TaskCompletionSource<ChatMessageReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken observed = default;
            bridge.MessageReadBehavior = token => { observed = token; return response.Task; };
            var pending = provider.LoadToolOutputAsync(request, CancellationToken.None);
            bridge.RaiseToolDetailsProfile(new(2, false));
            Assert.True(observed.IsCancellationRequested);
            bridge.RaiseToolDetailsProfile(new(2, true));
            response.SetResult(new(ChatMessageReadStatus.Available, RecoveryHistory(false, "Recovered").Messages.Last()));
            Assert.Equal(ChatToolOutputStatus.Stale, (await pending).Status);
            Assert.Equal(ChatToolOutputStatus.Stale, (await provider.LoadToolOutputAsync(request, CancellationToken.None)).Status);
            Assert.Single(bridge.MessageReads);
            var current = request with { Profile = bridge.ToolDetailsProfileState };
            Assert.Equal(ChatToolOutputStatus.Loaded, (await provider.LoadToolOutputAsync(current, CancellationToken.None)).Status);
            Assert.Equal(2, bridge.MessageReads.Count);
        }
    }

    [Fact]
    public async Task ToolRecovery_UnverifiedProfileNeverDispatches()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = await PrepareRecovery(bridge, provider);
            Assert.Equal(ChatToolOutputStatus.Stale,
                (await provider.LoadToolOutputAsync(request with { Profile = default }, CancellationToken.None)).Status);
            bridge.RaiseToolDetailsProfile(default);
            Assert.Equal(ChatToolOutputStatus.Stale, (await provider.LoadToolOutputAsync(request, CancellationToken.None)).Status);
            Assert.Empty(bridge.MessageReads);
        }
    }

    [Fact]
    public async Task ToolRecovery_ReconnectedReaderCannotUsePreviousConnectionHistory()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var old = await PrepareRecovery(bridge, provider);
            var history = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.HistoryBehavior = _ => history.Task;
            bridge.MessageReadBehavior = _ => Task.FromResult(new ChatMessageReadResult(ChatMessageReadStatus.Available,
                RecoveryHistory(false, "Recovered").Messages.Last()));
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.ChatMessageReadConnectionEpoch = 2;
            bridge.RaiseToolDetailsProfile(new(2, true));
            bridge.RaiseStatus(ConnectionStatus.Connected);
            try
            {
                var rebound = old with { ConnectionEpoch = 2, Profile = bridge.ToolDetailsProfileState };
                Assert.Equal(ChatToolOutputStatus.Stale,
                    (await provider.LoadToolOutputAsync(rebound, CancellationToken.None)).Status);
                Assert.Empty(bridge.MessageReads);
            }
            finally { history.TrySetResult(RecoveryHistory(true, "Current preview")); }
            await provider.LoadHistoryAsync("main", force: true, authoritative: true);
            var snapshot = await provider.LoadAsync();
            var current = old with { ConnectionEpoch = 2, Profile = bridge.ToolDetailsProfileState,
                HistoryRevision = snapshot.HistoryRevisions!.GetValueOrDefault("main") };
            Assert.Equal(ChatToolOutputStatus.Loaded,
                (await provider.LoadToolOutputAsync(current, CancellationToken.None)).Status);
        }
    }

    [Fact]
    public async Task ToolDiffFacts_SameWriteGivesTheSameCountsLiveAndAfterHistoryReload()
    {
        // An overwrite: the content has two lines, but the result says one line was replaced and one added.
        const string details = """{"created":false,"diff":"-1 old\n+1 new\n+2 more"}""";
        var live = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), ChatEventMapper.Map(MakeAgentEvent("tool",
            """{"phase":"start","name":"write","toolCallId":"call","args":{"path":"a.txt","content":"new\nmore"}}""",
            runId: "r")).Event!);
        live = ChatTimelineReducer.Apply(live, ChatEventMapper.Map(MakeAgentEvent("tool",
            $$$"""{"phase":"result","toolCallId":"call","result":{"content":[{"type":"text","text":"Wrote"}],"details":{{{details}}}}}""",
            runId: "r")).Event!);
        var liveCounts = ChatToolDiffStats.Resolve(Assert.Single(live.Entries));
        Assert.Equal(new ChatToolDiffStat(2, 1), liveCounts);

        using var json = JsonDocument.Parse($$$"""
            {"sessionId":"session","messages":[
              {"role":"assistant","__openclaw":{"id":"input","runId":"r"},
               "content":[{"type":"toolCall","id":"call","name":"write","arguments":{"path":"a.txt","content":"new\nmore"}}]},
              {"role":"toolResult","toolCallId":"call","toolName":"write","__openclaw":{"id":"result","runId":"r"},
               "content":"Wrote","details":{{{details}}}}
            ]}
            """);
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.HistoryBehavior = _ => Task.FromResult(ParseHistoryPayload(json.RootElement));
            bridge.IsConnected = true;
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
            var history = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.ToolCall);
            Assert.Equal(liveCounts, ChatToolDiffStats.Resolve(history));
        }
    }

    [Fact]
    public async Task TypedNotices_BecomeDimStatusRowsAndHiddenNoticesDisappear()
    {
        const string skillNotice =
            """{"role":"assistant","content":[],"openclawDeliveryMirror":{"kind":"plugin-notice","pluginId":"skill-workshop","type":"skills-changed","data":{"agentId":"main","runId":"review-1","skills":[{"name":"pdf","action":"created"}]}}}""";
        using var json = JsonDocument.Parse("""
            {"messages":[
              {"role":"user","content":"[System] Gateway restarted","provenance":{"kind":"internal_system","sourceTool":"restart"}},
              {"role":"user","content":"[System] Workspace rules","provenance":{"kind":"internal_system","sourceTool":"cli_harness_context"}},
            """ + skillNotice + """
            ,
              {"role":"user","content":"Hi"}
            ]}
            """);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.HistoryBehavior = _ => Task.FromResult(ParseHistoryPayload(json.RootElement));
            bridge.IsConnected = true;
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
            var history = (await provider.LoadAsync()).Timelines["main"].Entries;
            Assert.Collection(history,
                entry => Assert.Equal((ChatTimelineItemKind.Status, ChatTone.Dim, "Workspace rules"), (entry.Kind, entry.Tone, entry.Text)),
                entry => Assert.Equal((ChatTimelineItemKind.Status, ChatTone.Dim, "pdf"), (entry.Kind, entry.Tone, entry.Text)),
                entry => Assert.Equal(ChatTimelineItemKind.User, entry.Kind));

            // A replayed live copy of the same review notice adds nothing; a new one adds one row.
            ChatMessageInfo Live(string runId)
            {
                using var message = JsonDocument.Parse(skillNotice.Replace("review-1", runId, StringComparison.Ordinal));
                return new ChatMessageInfo
                {
                    SessionKey = "main", Role = "assistant", Text = "", IsTranscriptSnapshot = true,
                    Presentation = OpenClawGatewayClient.ReadChatPresentation(message.RootElement),
                };
            }
            var published = snapshots.Count;
            bridge.RaiseChat(Live("review-1"));
            Assert.Equal(published, snapshots.Count);
            var fresh = Live("review-2");
            bridge.RaiseChat(fresh);
            Assert.True(fresh.IsNotificationSuppressed);
            var live = snapshots[^1].Timelines["main"].Entries;
            Assert.Equal(4, live.Count);
            Assert.Equal("review-2", provider.GetEntryMetadata("main")[live[^1].Id].Presentation?.SkillChanges?.RunId);
        }
    }

    [Theory]
    [InlineData(false, "cron", "Routine completed successfully.", "Routine completed successfully.")]
    [InlineData(true, "cron", "Routine completed successfully.", "Routine completed successfully.")]
    [InlineData(false, "cron", "Routine completed successfully. Additional details.", "Routine completed successfully. Additional details.")]
    [InlineData(true, "cron", "Routine completed successfully. Additional details.", "Routine completed successfully. Additional details.")]
    [InlineData(false, "cli_harness_context", "Routine completed successfully. Additional details.", " Additional details.")]
    [InlineData(true, "cli_harness_context", "Routine completed successfully. Additional details.", " Additional details.")]
    [InlineData(false, "plugin:focus", "Routine completed successfully. Additional details.", " Additional details.")]
    [InlineData(true, "plugin:focus", "Routine completed successfully. Additional details.", " Additional details.")]
    public async Task TypedSystemNotices_PreserveTurnBoundariesInHistoryAndLive(
        bool live, string sourceTool, string secondReply, string expectedSecondReply)
    {
        using var json = JsonDocument.Parse($$$"""
            {"messages":[
              {"role":"assistant","content":"Routine completed successfully."},
              {"role":"user","content":"[System] Run routine again",
               "provenance":{"kind":"internal_system","sourceTool":"{{{sourceTool}}}"}},
              {"role":"assistant","content":"{{{secondReply}}}"}
            ]}
            """);
        var history = ParseHistoryPayload(json.RootElement);
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        if (live)
        {
            await provider.LoadAsync();
            foreach (var message in history.Messages)
            {
                message.IsTranscriptSnapshot = true;
                bridge.RaiseChat(message);
            }
        }
        else
        {
            bridge.HistoryBehavior = _ => Task.FromResult(history);
            bridge.IsConnected = true;
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
        }

        var entries = (await provider.LoadAsync()).Timelines["main"].Entries;
        Assert.Equal(["Routine completed successfully.", expectedSecondReply],
            entries.Where(entry => entry.Kind == ChatTimelineItemKind.Assistant).Select(entry => entry.Text));
        Assert.Equal("Run routine again", Assert.Single(entries, entry => entry.Kind == ChatTimelineItemKind.Status).Text);
        Assert.DoesNotContain(entries, entry => entry.Kind == ChatTimelineItemKind.User);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunFailureNotice_ReplacesOnlyItsTerminalErrorInEitherArrivalOrder(bool noticeFirst)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "failed-run"));
        var notice = new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", IsTranscriptSnapshot = true,
            Presentation = new(RunFailure: new("failed-run", "Detailed failure")),
        };
        var terminal = new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", RunId = "failed-run",
            State = "error", ErrorMessage = "Raw terminal error",
        };

        bridge.RaiseChat(noticeFirst ? notice : terminal);
        bridge.RaiseChat(noticeFirst ? terminal : notice);
        bridge.RaiseChat(terminal);
        bridge.RaiseChat(notice);

        var timeline = snapshots[^1].Timelines["main"];
        Assert.False(timeline.TurnActive);
        Assert.DoesNotContain(timeline.Entries, entry => entry.Text == "Raw terminal error");
        var row = Assert.Single(timeline.Entries, entry => entry.Text == "Detailed failure");
        Assert.Equal("failed-run", provider.GetEntryMetadata("main")[row.Id].Presentation?.RunFailure?.RunId);
    }

    [Theory]
    [InlineData("lifecycle", "phase")]
    [InlineData("job", "state")]
    public async Task GatewayFailureReason_AppearsOnceWhenTerminalChatFrameRepeatsIt(string stream, string stateField)
    {
        const string reason = "Couldn't connect to the AI service. Check your connection, then try again.";
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "failed-run"));

        bridge.RaiseAgent(MakeAgentEvent(
            stream,
            JsonSerializer.Serialize(new Dictionary<string, string> { [stateField] = "error", ["error"] = reason }),
            runId: "failed-run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", RunId = "failed-run",
            State = "error", ErrorMessage = reason,
        });

        var timeline = snapshots[^1].Timelines["main"];
        Assert.False(timeline.TurnActive);
        Assert.Single(timeline.Entries, entry => entry.Kind == ChatTimelineItemKind.Status && entry.Text == reason);
        Assert.DoesNotContain(timeline.Entries, entry => entry.Text == "Agent error");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GatewayFailureReason_WithRedactedUrlAppearsOnceInEitherArrivalOrder(bool chatFrameFirst)
    {
        const string reason = "Request to https://provider.example/v1/chat?api_key=querysecretvalue failed";
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "failed-run"));
        var lifecycle = MakeAgentEvent(
            "lifecycle",
            JsonSerializer.Serialize(new Dictionary<string, string> { ["phase"] = "error", ["error"] = reason }),
            runId: "failed-run");
        var terminal = new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", RunId = "failed-run",
            State = "error", ErrorMessage = reason,
        };

        if (chatFrameFirst)
            bridge.RaiseChat(terminal);
        bridge.RaiseAgent(lifecycle);
        if (!chatFrameFirst)
            bridge.RaiseChat(terminal);

        var timeline = snapshots[^1].Timelines["main"];
        Assert.False(timeline.TurnActive);
        var row = Assert.Single(timeline.Entries, entry =>
            entry.Kind == ChatTimelineItemKind.Status && entry.Tone == ChatTone.Error);
        Assert.StartsWith("Request to https://", row.Text);
        Assert.DoesNotContain("querysecretvalue", row.Text);
    }

    [Fact]
    public async Task GatewayFailureReason_KeepsADifferentTerminalChatError()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "failed-run"));

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"error","error":"model unreachable"}""", runId: "failed-run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", RunId = "failed-run",
            State = "error", ErrorMessage = "provider returned 503",
        });

        var entries = snapshots[^1].Timelines["main"].Entries;
        Assert.Single(entries, entry => entry.Text == "model unreachable");
        Assert.Single(entries, entry => entry.Text == "provider returned 503");
    }

    [Fact]
    public async Task RunFailureNotice_DoesNotRemoveAnotherRunsError()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        foreach (var run in new[] { "first", "second" })
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: run));
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "assistant", RunId = run,
                State = "error", ErrorMessage = run + " failed",
            });
        }
        Assert.Contains(snapshots[^1].Timelines["main"].Entries, entry => entry.Text == "second failed");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", IsTranscriptSnapshot = true,
            Presentation = new(RunFailure: new("first", "First run details")),
        });

        var entries = snapshots[^1].Timelines["main"].Entries;
        Assert.Contains(entries, entry => entry.Text == "second failed");
        Assert.DoesNotContain(entries, entry => entry.Text == "first failed");
        Assert.Single(entries, entry => entry.Text == "First run details");
    }

    [Fact]
    public void ToolDiffFacts_MergeKeepsTheCopyThatCarriedResultDetails()
    {
        var bare = new ChatTimelineItem("h", ChatTimelineItemKind.ToolCall, "", ToolName: "write",
            ToolResult: ChatToolCallStatus.Success, ToolCallId: "call");
        var detailed = bare with { Id = "l", ToolResultDiffFacts = new(2, 1) };
        Assert.Equal(new ChatToolResultDiffFacts(2, 1), ChatHistoryState.KeepToolResultFacts(bare, detailed).ToolResultDiffFacts);
        Assert.Same(detailed, ChatHistoryState.KeepToolResultFacts(detailed, bare));
        Assert.Null(ChatHistoryState.KeepToolResultFacts(bare, detailed with { ToolCallId = "other" }).ToolResultDiffFacts);
    }

    [Fact]
    public async Task WorkspaceFile_ForwardsRowIdentityAndClassifiesOutcomes()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var request = new ChatWorkspaceFileRequest("main", "skills/SKILL.md");
            Assert.Equal(ChatWorkspaceFileStatus.Stale, (await provider.LoadWorkspaceFileAsync(request, CancellationToken.None)).Status);
            Assert.Empty(bridge.SessionFileReads);
            bridge.IsConnected = true;
            Assert.Equal(ChatWorkspaceFileStatus.Unsupported, (await provider.LoadWorkspaceFileAsync(request, CancellationToken.None)).Status);
            bridge.SessionFileBehavior = (key, path, _) => Task.FromResult(new SessionFileContent { Key = key, Path = path, Content = "# Skill" });
            Assert.Equal(new ChatWorkspaceFileResult(ChatWorkspaceFileStatus.Loaded, "# Skill"),
                await provider.LoadWorkspaceFileAsync(request, CancellationToken.None));
            bridge.SessionFileBehavior = (key, path, _) => Task.FromResult(new SessionFileContent { Key = key, Path = path, Missing = true });
            Assert.Equal(ChatWorkspaceFileStatus.Missing, (await provider.LoadWorkspaceFileAsync(request, CancellationToken.None)).Status);
            bridge.SessionFileBehavior = (_, _, _) => Task.FromException<SessionFileContent>(new InvalidOperationException("outside workspace"));
            Assert.Equal(ChatWorkspaceFileStatus.Unavailable, (await provider.LoadWorkspaceFileAsync(request, CancellationToken.None)).Status);
            Assert.All(bridge.SessionFileReads, read => Assert.Equal(("main", "skills/SKILL.md", 1L), read));
        }
    }

    [Theory]
    [InlineData(null, "utf8", null, "Loaded")]
    [InlineData(null, "base64", "image", "NotPreviewable")]
    [InlineData(null, null, "unsupported", "NotPreviewable")]
    [InlineData("outside_session_boundary", null, null, "Unavailable")]
    public void WorkspaceFile_ShowsOnlyUtf8TextAndMapsRefusedReads(
        string? reason, string? encoding, string? preview, string expected)
    {
        var file = new SessionFileContent { Key = "main", Path = "a.png", Content = reason is null ? "iVBORw0KGgo=" : null,
            Missing = reason is not null, Reason = reason, ContentEncoding = encoding, PreviewKind = preview };
        Assert.Equal(expected, OpenClawChatDataProvider.ClassifyWorkspaceFile(file).Status.ToString());
        // A file that exists but sent no content (too large) is not "missing".
        Assert.Equal(ChatWorkspaceFileStatus.NotPreviewable, OpenClawChatDataProvider.ClassifyWorkspaceFile(
            new SessionFileContent { Key = "main", Path = "big.log", Size = 50_000_000 }).Status);
    }

    [Theory]
    [InlineData("text/plain", "Hello", "Loaded")]
    [InlineData("application/json", "{\"ok\":true}", "Loaded")]
    [InlineData("application/zip", "PK", "NotPreviewable")]
    [InlineData("text/plain", "binary\0data", "NotPreviewable")]
    [InlineData("text/plain", "", "Loaded")]
    public void ArtifactPreview_ClassifiesTextWithoutTreatingBinaryAsText(string mime, string content, string expected)
    {
        var result = OpenClawChatDataProvider.ClassifyAssistantFile(
            new(AssistantMediaResolutionStatus.Ready, System.Text.Encoding.UTF8.GetBytes(content), mime));
        Assert.Equal(expected, result.Status.ToString());
        if (expected == "Loaded")
            Assert.Equal(content, result.Content);
        Assert.Equal(ChatWorkspaceFileStatus.NotPreviewable,
            OpenClawChatDataProvider.ClassifyAssistantFile(new(AssistantMediaResolutionStatus.Ready, [0xff], "text/plain")).Status);
    }

    [Theory]
    [InlineData("application/zip", 64690236L)]
    [InlineData("image/png", 2048L)]
    [InlineData("text/plain", 1048577L)]
    public async Task ArtifactPreview_KnownBinaryOrOversizedAttachmentIsNotPreviewableWithoutAGatewayRead(
        string mime, long size)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.IsConnected = true;
            var reads = 0;
            bridge.MediaBehavior = (_, _, _) =>
            {
                reads++;
                return Task.FromResult(AssistantMediaResolutionResult.Unavailable);
            };
            var result = await provider.LoadWorkspaceFileAsync(
                new ChatWorkspaceFileRequest("main", "agent-images.zip", "artifact-2", null, mime, size),
                CancellationToken.None);
            Assert.Equal(ChatWorkspaceFileStatus.NotPreviewable, result.Status);
            Assert.Equal(0, reads);
        }
    }

    [Fact]
    public async Task ArtifactPreview_PreservesArtifactScopeRedactsTextAndDiscardsReconnectResult()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.IsConnected = true;
            var response = new TaskCompletionSource<AssistantMediaResolutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.MediaBehavior = (session, media, _) =>
            {
                Assert.Equal("main", session);
                Assert.Equal("artifact-1", media.ArtifactId);
                Assert.Equal("agent-1", media.AgentId);
                Assert.Null(media.FileName);
                return response.Task;
            };
            var request = new ChatWorkspaceFileRequest("main", "hello.txt", "artifact-1", "agent-1");
            var pending = provider.LoadWorkspaceFileAsync(request, CancellationToken.None);
            response.SetResult(new(AssistantMediaResolutionStatus.Ready,
                System.Text.Encoding.UTF8.GetBytes("api_key=sk-secret-value"), "text/plain"));
            var loaded = await pending;
            Assert.Equal(ChatWorkspaceFileStatus.Loaded, loaded.Status);
            Assert.DoesNotContain("sk-secret-value", loaded.Content);
            Assert.Empty(bridge.SessionFileReads);

            response = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = provider.LoadWorkspaceFileAsync(request, CancellationToken.None);
            bridge.ChatMessageReadConnectionEpoch = 2;
            response.SetResult(new(AssistantMediaResolutionStatus.Ready, [65], "text/plain"));
            Assert.Equal(ChatWorkspaceFileStatus.Stale, (await pending).Status);
        }
    }

    [Fact]
    public void WorkspaceFile_RedactsSecretsAndEscapesHiddenCharacters()
    {
        const string secret = "sk-live-0123456789abcdefghijklmnop";
        var result = OpenClawChatDataProvider.ClassifyWorkspaceFile(new SessionFileContent
        {
            Key = "main", Path = ".env", ContentEncoding = "utf8", PreviewKind = "text",
            Content = $"API_KEY={secret}\r\nPASSWORD=hunter2-example\nNAME=ok\u202Egnp.exe\tend\n" +
                "-----BEGIN PRIVATE KEY-----\nMIIBVAIBADANBgkqhkiG9w0BAQEFAASC\n-----END PRIVATE KEY-----\nAFTER=visible\n",
        });
        Assert.Equal(ChatWorkspaceFileStatus.Loaded, result.Status);
        var content = Assert.IsType<string>(result.Content);
        Assert.DoesNotContain("MIIBVAIBADANBgkqhkiG9w0BAQEFAASC", content);
        Assert.Contains("AFTER=visible", content);
        Assert.DoesNotContain(secret, content);
        Assert.DoesNotContain("hunter2-example", content);
        Assert.DoesNotContain('\u202E', content);
        Assert.Contains("\\u{202E}", content);
        Assert.Contains("NAME=ok", content);
        Assert.Contains("\tend\n", content);
        Assert.DoesNotContain('\r', content);
    }

    [Fact]
    public void WorkspaceFile_RedactsASecretWhoseHiddenNameAndValueSpanLines()
    {
        var result = OpenClawChatDataProvider.ClassifyWorkspaceFile(new SessionFileContent
        {
            Key = "main", Path = "config.json", ContentEncoding = "utf8", PreviewKind = "text",
            Content = "{\n  \"pass\u200Bword\":\n    \"Hunter2-Example-Value-9876\",\n  \"name\": \"visible\"\n}",
        });
        var content = Assert.IsType<string>(result.Content);
        Assert.DoesNotContain("Hunter2-Example-Value-9876", content);
        Assert.Contains("\"name\": \"visible\"", content);
    }

    [Fact]
    public void WorkspaceFile_BoundsTheTextShownInTheTab()
    {
        var result = OpenClawChatDataProvider.ClassifyWorkspaceFile(new SessionFileContent
        {
            Key = "main", Path = "big.log", ContentEncoding = "utf8", PreviewKind = "text",
            Content = string.Join('\n', Enumerable.Repeat("plain log line", 20_000)),
        });
        var content = Assert.IsType<string>(result.Content);
        Assert.True(content.Length <= OpenClawChatDataProvider.MaxWorkspaceFileDisplayChars + 32, content.Length.ToString());
        Assert.StartsWith("plain log line\n", content);
        Assert.EndsWith(OpenClaw.Shared.ExecApprovals.ExecApprovalCommandDisplaySanitizer.TruncationMarker, content);
    }

    [Fact]
    public void WorkspaceFile_CuttingALongFileNeverShowsHalfAKey()
    {
        // The key starts just before the input limit, so its END line is cut off.
        var padding = string.Join('\n', Enumerable.Repeat(new string('x', 99), 2620));
        var content = padding + "\n-----BEGIN PRIVATE KEY-----\nMIIBVAIBADANBgkqhkiG9w0BAQEFAASC\n" +
            string.Join('\n', Enumerable.Repeat("AT4wggE6AgEAAkEAq7BFUpkGp3LQmlQ", 400)) + "\n-----END PRIVATE KEY-----\n";
        var shown = OpenClaw.Shared.ExecApprovals.ExecApprovalCommandDisplaySanitizer.SanitizeDocumentText(content, int.MaxValue);
        Assert.DoesNotContain("MIIBVAIBADANBgkqhkiG9w0BAQEFAASC", shown);
        Assert.DoesNotContain("AT4wggE6AgEAAkEAq7BFUpkGp3LQmlQ", shown);
    }

    [Fact]
    public async Task WorkspaceFile_PassesCancellationToTheBridgeAndHandshakePendingIsRetryable()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.IsConnected = true;
            CancellationToken observed = default;
            var blocked = new TaskCompletionSource<SessionFileContent>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.SessionFileBehavior = (_, _, token) =>
            {
                observed = token;
                token.Register(() => blocked.TrySetCanceled(token));
                return blocked.Task;
            };
            using var cancellation = new CancellationTokenSource();
            var pending = provider.LoadWorkspaceFileAsync(new("main", "a.txt"), cancellation.Token);
            cancellation.Cancel();
            Assert.True(observed.IsCancellationRequested);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

            bridge.SessionFileBehavior = (_, _, _) => Task.FromException<SessionFileContent>(
                new InvalidOperationException("Gateway handshake has not completed; refusing to send 'sessions.files.get'"));
            Assert.Equal(ChatWorkspaceFileStatus.Unavailable,
                (await provider.LoadWorkspaceFileAsync(new("main", "a.txt"), CancellationToken.None)).Status);
        }
    }

    [Fact]
    public async Task WorkspaceFile_ReconnectDuringReadDiscardsTheOldConnectionsContent()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.IsConnected = true;
            var response = new TaskCompletionSource<SessionFileContent>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.SessionFileBehavior = (_, _, _) => response.Task;
            var pending = provider.LoadWorkspaceFileAsync(new("main", "a.txt"), CancellationToken.None);
            bridge.ChatMessageReadConnectionEpoch = 2;
            response.SetResult(new SessionFileContent { Key = "main", Path = "a.txt", Content = "old connection" });
            Assert.Equal(new ChatWorkspaceFileResult(ChatWorkspaceFileStatus.Stale), await pending);
        }
    }

    private sealed class ChatActivityCollector : IDisposable
    {
        private readonly ActivityListener _listener;

        public ChatActivityCollector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == OpenClawActivitySourceName.OpenClaw.ToTelemetryName(),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => Stopped.Enqueue(activity),
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public ConcurrentQueue<Activity> Stopped { get; } = [];

        public void Dispose() => _listener.Dispose();
    }

    private sealed class ChatMetricCollector : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Name, KeyValuePair<string, object?>[] Tags)> _measurements = [];

        public ChatMetricCollector()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == OpenClawMeterName.OpenClaw.ToTelemetryName() &&
                    instrument.Name.StartsWith("openclaw.chat.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
                _measurements.Enqueue((instrument.Name, tags.ToArray())));
            _listener.Start();
        }

        public string[] TagsFor(string metricName, string tagName) =>
            _measurements
                .Where(measurement => measurement.Name == metricName)
                .Select(measurement =>
                    measurement.Tags.First(tag => tag.Key == tagName).Value?.ToString() ?? string.Empty)
                .ToArray();

        public void Dispose() => _listener.Dispose();
    }

    private sealed class FakeBridge : IChatGatewayBridge
    {
        public bool IsConnected { get; set; }
        public ChatToolDetailsProfileState ToolDetailsProfileState { get; set; }
        public event EventHandler? ToolDetailsInvalidated;
        public void RaiseToolDetailsProfile(ChatToolDetailsProfileState profile)
        {
            ToolDetailsProfileState = profile;
            ToolDetailsInvalidated?.Invoke(this, EventArgs.Empty);
        }
        public ConnectionStatus CurrentStatus { get; set; }
        public string? MainSessionKey { get; set; }
        public string DefaultAgentId { get; set; } = "main";
        public string? CanonicalMainSessionKey =>
            MainSessionKey is { Length: > 0 } main && !main.Contains(':') ? $"agent:{DefaultAgentId}:{main}" : MainSessionKey;
        public bool HasHandshakeSnapshot { get; set; }
        public List<string> SentMessages { get; } = new();
        public List<string?> SentSessionKeys { get; } = new();
        public List<string?> SentSessionIds { get; } = new();
        public List<IReadOnlyList<ChatAttachment>?> SentAttachments { get; } = new();
        public List<string?> SentIdempotencyKeys { get; } = new();
        public Queue<ChatSendResult> SendResults { get; } = new();
        public List<string> AbortedRunIds { get; } = new();
        public Func<string, string?, string?, Task>? SendBehavior { get; set; }
        public Func<string, string, Task>? PatchSessionModelBehavior { get; set; }
        public Func<string, Task>? ClearSessionModelBehavior { get; set; }
        public Func<string, string, Task>? PatchSessionThinkingLevelBehavior { get; set; }
        public Func<string, Task>? ClearSessionThinkingLevelBehavior { get; set; }
        public Func<string?, Task<ChatHistoryInfo>>? HistoryBehavior { get; set; }
        public Func<ChatHistoryPageRequest, Task<ChatHistoryInfo>>? OlderHistoryBehavior { get; set; }
        public List<ChatHistoryPageRequest> OlderHistoryRequests { get; } = [];
        public long? ChatMessageReadConnectionEpoch { get; set; } = 1;
        public Func<string, ChatMediaContentInfo, CancellationToken, Task<AssistantMediaResolutionResult>>? MediaBehavior { get; set; }
        public Task<AssistantMediaResolutionResult> ResolveAssistantMediaAsync(
            string sessionKey, ChatMediaContentInfo media, CancellationToken cancellationToken = default) =>
            MediaBehavior?.Invoke(sessionKey, media, cancellationToken) ?? Task.FromResult(AssistantMediaResolutionResult.Unavailable);
        public Func<string, string, CancellationToken, Task<SessionFileContent>>? SessionFileBehavior { get; set; }
        public List<(string Key, string Path, long Epoch)> SessionFileReads { get; } = [];
        public Task<SessionFileContent> GetSessionFileAsync(
            string sessionKey, string path, long expectedConnectionEpoch, CancellationToken cancellationToken)
        {
            SessionFileReads.Add((sessionKey, path, expectedConnectionEpoch));
            return SessionFileBehavior?.Invoke(sessionKey, path, cancellationToken) ??
                Task.FromResult(new SessionFileContent { Key = sessionKey, Path = path, IsSupported = false });
        }
        public Func<CancellationToken, Task<ChatMessageReadResult>>? MessageReadBehavior { get; set; }
        public List<(string Key, string Session, string Message, int MaxChars, long Epoch)> MessageReads { get; } = [];
        public Task<ChatMessageReadResult> RequestChatMessageAsync(
            string sessionKey, string sessionId, string messageId, int maxChars,
            long expectedConnectionEpoch, CancellationToken cancellationToken)
        {
            MessageReads.Add((sessionKey, sessionId, messageId, maxChars, expectedConnectionEpoch));
            return MessageReadBehavior?.Invoke(cancellationToken) ??
                Task.FromResult(new ChatMessageReadResult(ChatMessageReadStatus.Unsupported));
        }
        public Func<string, Task<JsonElement>>? AgentIdentityBehavior { get; set; }
        public List<string> RequestedAgentIdentityIds { get; } = new();
        public Func<string, Task>? AbortBehavior { get; set; }
        public SessionInfo[] Sessions { get; set; } = Array.Empty<SessionInfo>();
        public ModelsListInfo? CurrentModels { get; set; }
        public bool SupportsSessionScopedModelCatalog { get; set; }
        public Func<string, Task<ModelsListInfo?>>? SessionModelsBehavior { get; set; }
        public List<string> RequestedSessionModelKeys { get; } = new();
        // Configurable commands.list result + a call counter for the
        // request/response protocol API.
        public CommandCatalog CommandCatalogResult { get; set; } = new CommandCatalog { IsSupported = true };
        public Func<CommandCatalogQuery?, Task<CommandCatalog>>? ListCommandsBehavior { get; set; }
        public int ListCommandsCallCount { get; private set; }
        public CommandCatalogQuery? LastListCommandsQuery { get; private set; }
        public SessionCreateResult CreateSessionResult { get; set; } = new()
        {
            Ok = true,
            Key = "agent:main:new-session"
        };
        public List<SessionCreateRequest> CreateSessionRequests { get; } = new();
        public List<string> ResetSessionKeys { get; } = new();
        public SessionResetResult ResetSessionResult { get; set; } = new()
        {
            Ok = true,
            Key = "main"
        };
        public List<string> CompactSessionKeys { get; } = new();
        public List<string> ModelCompactSessionKeys { get; } = new();
        public SessionCompactResult CompactSessionResult { get; set; } = new()
        {
            Ok = true,
            Key = "main",
            Compacted = true
        };
        public Func<string, Task<SessionCompactResult>>? CompactSessionBehavior { get; set; }
        public int RequestSessionsCallCount { get; private set; }
        public List<string?> RequestedHistoryKeys { get; } = new();

        public SessionInfo[] GetSessionList() => Sessions;
        public ModelsListInfo? GetCurrentModelsList() => CurrentModels;
        public Task<ModelsListInfo?> RequestSessionModelsListAsync(string sessionKey)
        {
            RequestedSessionModelKeys.Add(sessionKey);
            return SessionModelsBehavior?.Invoke(sessionKey) ?? Task.FromResult<ModelsListInfo?>(null);
        }
        public void StartProactiveBootstrap() { }

        public Task<CommandCatalog> ListCommandsAsync(CommandCatalogQuery? query = null)
        {
            ListCommandsCallCount++;
            LastListCommandsQuery = query;
            return ListCommandsBehavior?.Invoke(query) ?? Task.FromResult(CommandCatalogResult);
        }

        public Task<SessionCreateResult> CreateSessionAsync(SessionCreateRequest request)
        {
            CreateSessionRequests.Add(request);
            if (PendingCreateSession is { } pending)
            {
                PendingCreateSession = null;
                return pending.Task;
            }
            return Task.FromResult(CreateSessionResultQueue.TryDequeue(out var queued) ? queued : CreateSessionResult);
        }
        public Queue<SessionCreateResult> CreateSessionResultQueue { get; } = new();
        public TaskCompletionSource<SessionCreateResult>? PendingCreateSession { get; set; }

        public Task<bool> ResetSessionAsync(string sessionKey)
        {
            ResetSessionKeys.Add(sessionKey);
            return Task.FromResult(true);
        }

        public Task<SessionResetResult> ResetSessionDetailedAsync(string sessionKey)
        {
            ResetSessionKeys.Add(sessionKey);
            return Task.FromResult(ResetSessionResult);
        }

        public Task<bool> CompactSessionAsync(string sessionKey, int maxLines = 400)
        {
            CompactSessionKeys.Add(sessionKey);
            return Task.FromResult(true);
        }

        public Task<SessionCompactResult> CompactSessionDetailedAsync(string sessionKey)
        {
            ModelCompactSessionKeys.Add(sessionKey);
            return CompactSessionBehavior?.Invoke(sessionKey) ?? Task.FromResult(CompactSessionResult);
        }

        public Task RequestSessionsAsync()
        {
            RequestSessionsCallCount++;
            return Task.CompletedTask;
        }

        public Task<JsonElement> RequestAgentIdentityAsync(string agentId)
        {
            RequestedAgentIdentityIds.Add(agentId);
            return AgentIdentityBehavior?.Invoke(agentId) ??
                Task.FromException<JsonElement>(new NotSupportedException());
        }

        public Task SendChatMessageAsync(string message, string? sessionKey, string? sessionId, IReadOnlyList<ChatAttachment>? attachments = null)
            => SendChatMessageForRunAsync(message, sessionKey, sessionId, attachments);

        public async Task<ChatSendResult> SendChatMessageForRunAsync(
            string message,
            string? sessionKey,
            string? sessionId,
            IReadOnlyList<ChatAttachment>? attachments = null,
            string? idempotencyKey = null)
        {
            SentMessages.Add(message);
            SentSessionKeys.Add(sessionKey);
            SentSessionIds.Add(sessionId);
            SentAttachments.Add(attachments?.ToArray());
            SentIdempotencyKeys.Add(idempotencyKey);
            if (SendBehavior is not null)
                await SendBehavior(message, sessionKey, sessionId);

            return SendResults.Count > 0 ? SendResults.Dequeue() : new ChatSendResult();
        }

        public Task PatchSessionModelAsync(string sessionKey, string model)
        {
            PatchedModelKeys.Add(sessionKey);
            PatchedModels.Add(model);
            return PatchSessionModelBehavior?.Invoke(sessionKey, model) ?? Task.CompletedTask;
        }
        public List<string> PatchedModelKeys { get; } = new();
        public List<string> PatchedModels { get; } = new();
        public Task ClearSessionModelAsync(string sessionKey)
        {
            ClearedModelKeys.Add(sessionKey);
            return ClearSessionModelBehavior?.Invoke(sessionKey) ?? Task.CompletedTask;
        }
        public List<string> ClearedModelKeys { get; } = new();
        public Task PatchSessionThinkingLevelAsync(string sessionKey, string thinkingLevel)
        {
            PatchedThinkingLevels.Add((sessionKey, thinkingLevel));
            return PatchSessionThinkingLevelBehavior?.Invoke(sessionKey, thinkingLevel) ?? Task.CompletedTask;
        }
        public List<(string SessionKey, string ThinkingLevel)> PatchedThinkingLevels { get; } = new();
        public Task ClearSessionThinkingLevelAsync(string sessionKey)
        {
            ClearedThinkingLevelKeys.Add(sessionKey);
            return ClearSessionThinkingLevelBehavior?.Invoke(sessionKey) ?? Task.CompletedTask;
        }
        public List<string> ClearedThinkingLevelKeys { get; } = new();

        public Task<ChatHistoryInfo> RequestChatHistoryAsync(string? sessionKey)
        {
            RequestedHistoryKeys.Add(sessionKey);
            return HistoryBehavior?.Invoke(sessionKey)
                ?? Task.FromResult(new ChatHistoryInfo { SessionKey = sessionKey ?? "" });
        }

        public Task<ChatHistoryInfo> RequestOlderChatHistoryAsync(string sessionKey, ChatHistoryPageRequest page)
        {
            OlderHistoryRequests.Add(page);
            return OlderHistoryBehavior!(page);
        }

        public Task SendChatAbortAsync(string runId, string? sessionKey = null)
        {
            AbortedRunIds.Add(runId);
            return AbortBehavior?.Invoke(runId) ?? Task.CompletedTask;
        }

        public List<(string Id, string Decision)> ResolvedApprovals { get; } = new();
        public Func<string, string, Task>? ResolveApprovalBehavior { get; set; }

        public Task ResolveExecApprovalAsync(string approvalId, string decision)
        {
            ResolvedApprovals.Add((approvalId, decision));
            return ResolveApprovalBehavior?.Invoke(approvalId, decision) ?? Task.CompletedTask;
        }

        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<SessionInfo[]>? SessionsUpdated;
        public event EventHandler<SessionUsageSnapshot>? SessionUsageSnapshotUpdated;
        public event EventHandler<SessionCommandResult>? SessionCommandCompleted;
        public event EventHandler<ChatMessageInfo>? ChatMessageReceived;
        public event EventHandler<AgentEventInfo>? AgentEventReceived;
        public event EventHandler<ModelsListInfo>? ModelsListUpdated;
        public event EventHandler? ModelCatalogInvalidated;
        public event EventHandler? PluginCapabilitiesUpdated;
        public bool IsDisposed { get; private set; }
        public int DisposeCount { get; private set; }

        public EventHandler<ConnectionStatus>? CaptureStatusChangedHandlers() => StatusChanged;
        public void RaiseStatus(ConnectionStatus s) { CurrentStatus = s; StatusChanged?.Invoke(this, s); }
        public void RaiseSessions(SessionInfo[] s, bool hasAuthoritativeUsage = true, long? timestamp = null, bool hasTimestamp = true, bool fromRoster = true)
        {
            if (fromRoster)
                foreach (var session in s)
                    session.IsGatewayListed = true;
            Sessions = s;
            SessionsUpdated?.Invoke(this, s);
            if (hasAuthoritativeUsage)
                SessionUsageSnapshotUpdated?.Invoke(this, new(s, hasTimestamp ? timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : null));
        }
        public void RaiseSessionCommandCompleted(SessionCommandResult result) => SessionCommandCompleted?.Invoke(this, result);
        public void RaiseChat(ChatMessageInfo m) => ChatMessageReceived?.Invoke(this, m);
        public void RaiseAgent(AgentEventInfo a) => AgentEventReceived?.Invoke(this, a);
        public void RaiseModels(ModelsListInfo m) { CurrentModels = m; ModelsListUpdated?.Invoke(this, m); }
        public void RaiseModelCatalogInvalidated() => ModelCatalogInvalidated?.Invoke(this, EventArgs.Empty);
        public void RaisePluginCapabilitiesUpdated() => PluginCapabilitiesUpdated?.Invoke(this, EventArgs.Empty);
        public void Dispose()
        {
            IsDisposed = true;
            DisposeCount++;
        }
    }

    private static async Task LoadKnownSessionAsync(
        FakeBridge bridge,
        OpenClawChatDataProvider provider,
        string sessionId = "session-1")
    {
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = sessionId,
            Messages = [],
        });
        await provider.LoadHistoryAsync(
            "main",
            force: true,
            authoritative: true);
    }

    private static (FakeBridge bridge, OpenClawChatDataProvider provider, List<ChatDataSnapshot> snapshots, List<ChatProviderNotification> notifications)
        CreateProvider(
            SessionInfo[]? initial = null,
            string? toolMetaCachePath = null,
            string? attachmentMetaCachePath = null,
            string? lastChatStatePath = null,
            TimeSpan? lastChatStateSaveDelay = null,
            Action? lastStateSaveReservedForTesting = null,
            Action? beforeSelectedStateSaveForTesting = null,
            Func<TimeSpan, CancellationToken, Func<Task>, Task>? historyRetryScheduler = null,
            Action? historyFailureReservedForTesting = null,
            Func<Func<Task>, Task>? deferredAbortScheduler = null,
            Action<Action>? post = null,
            TimeProvider? throughputTimeProvider = null,
            Func<Func<Task>, Task>? queueDrainScheduler = null)
    {
        var bridge = new FakeBridge { Sessions = initial ?? Array.Empty<SessionInfo>() };
        var provider = toolMetaCachePath is null && attachmentMetaCachePath is null && lastChatStatePath is null &&
            lastChatStateSaveDelay is null && historyRetryScheduler is null && historyFailureReservedForTesting is null &&
            lastStateSaveReservedForTesting is null && beforeSelectedStateSaveForTesting is null &&
            deferredAbortScheduler is null && post is null && throughputTimeProvider is null && queueDrainScheduler is null
            ? new OpenClawChatDataProvider(bridge)
            : new OpenClawChatDataProvider(
                bridge,
                post,
                toolMetaCacheFilePath: toolMetaCachePath ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "tool-metadata.json"),
                attachmentMetaCacheFilePath: attachmentMetaCachePath,
                lastChatStateFilePath: lastChatStatePath,
                lastChatStateSaveDelay: lastChatStateSaveDelay,
                historyRetryScheduler: historyRetryScheduler,
                historyFailureReservedForTesting: historyFailureReservedForTesting,
                deferredAbortScheduler: deferredAbortScheduler,
                throughputTimeProvider: throughputTimeProvider,
                queueDrainScheduler: queueDrainScheduler);
        provider.SetPersistenceTestHooks(
            lastStateSaveReservedForTesting,
            beforeSelectedStateSaveForTesting);
        var snapshots = new List<ChatDataSnapshot>();
        var notifications = new List<ChatProviderNotification>();
        provider.Changed += (_, e) => snapshots.Add(e.Snapshot);
        provider.NotificationRequested += (_, e) => notifications.Add(e.Notification);
        return (bridge, provider, snapshots, notifications);
    }

    private static ChatStatePersistence GetStatePersistence(
        OpenClawChatDataProvider provider) =>
        Assert.IsType<ChatStatePersistence>(
            typeof(OpenClawChatDataProvider)
                .GetField(
                    "_persistence",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(provider));

    private static void InvokeHandleOpenedLifecycle(
        OpenClawChatDataProvider provider,
        string threadId,
        ChatOpenedLifecycleTransition opened,
        ChatRuntimeGeneration generation) =>
        typeof(OpenClawChatDataProvider)
            .GetMethod(
                "HandleOpenedLifecycle",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!
            .Invoke(
                provider,
                [threadId, opened, generation]);

    private static SessionInfo MainSession() =>
        new() { Key = "main", IsMain = true, DisplayName = "Main session", Status = "active" };

    private static ChatHistoryInfo ParseHistoryPayload(JsonElement payload)
    {
        var parser = typeof(OpenClawGatewayClient).GetMethod(
            "ParseChatHistory",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(parser);
        return Assert.IsType<ChatHistoryInfo>(parser.Invoke(null, [payload, "main"]));
    }

    private static AgentEventInfo MakeAgentEvent(string stream, string json, string sessionKey = "main", string? runId = null)
    {
        var doc = JsonDocument.Parse(json);
        return new AgentEventInfo
        {
            Stream = stream,
            Data = doc.RootElement.Clone(),
            SessionKey = sessionKey,
            RunId = runId ?? string.Empty
        };
    }

    // Live chat delta frame; like the Gateway, text is the reply so far and the envelope supplies the run.
    private static ChatMessageInfo AssistantDelta(string text, string? runId = null, string sessionKey = "main") =>
        new()
        {
            SessionKey = sessionKey, RunId = runId, Role = "assistant", Text = text, State = "delta",
            Presentation = new(RunId: runId),
        };

    [Theory]
    [InlineData("/new", "New")]
    [InlineData(" /RESET ", "Reset")]
    [InlineData("/Compact", "Compact")]
    public void LifecycleCommandParser_RecognizesOnlyExactCommands(
        string text,
        string expected)
    {
        Assert.True(ChatLifecycleCommandParser.TryParse(text, hasAttachments: false, out var command));
        Assert.Equal(expected, command.ToString());
    }

    [Theory]
    [InlineData(182340L, 24110L, "saved 158.2k tokens (86.8%)")]
    [InlineData(80000L, 20000L, "saved 60k tokens (75%)")]
    [InlineData(1000L, 1L, "saved 999 tokens (99.9%)")]
    [InlineData(2000000L, 500000L, "saved 1.5M tokens (75%)")]
    [InlineData(2000000000L, 500000000L, "saved 1.5B tokens (75%)")]
    [InlineData(100L, 0L, "saved 100 tokens (100%)")]
    [InlineData(100L, 100L, "saved 0 tokens (0%)")]
    [InlineData(null, 10L, null)]
    [InlineData(100L, null, null)]
    [InlineData(0L, 0L, null)]
    [InlineData(-1L, 0L, null)]
    [InlineData(100L, -1L, null)]
    [InlineData(10L, 100L, null)]
    public void CompactionPresenter_StructuredStatusShowsOnlyMeasuredSavings(
        long? before, long? after, string? expectedDetail)
    {
        var entry = new ChatTimelineItem("compaction-1", ChatTimelineItemKind.Status, "Compacted");
        var metadata = new Dictionary<string, ChatEntryMetadata>
        {
            [entry.Id] = new(
                Timestamp: null,
                Model: null,
                OpenClawKind: "compaction",
                CompactionTokensBefore: before,
                CompactionTokensAfter: after),
        };

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var presentation = ChatCompactionPresenter.TryCreateForEntry(entry, metadata);
            Assert.NotNull(presentation);
            Assert.Equal("Context compacted", presentation.Title);
            Assert.Equal(expectedDetail, presentation.Detail);
            Assert.Equal(expectedDetail is null ? "Context compacted" : $"Context compacted, {expectedDetail}",
                presentation.AutomationName);
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
    }

    [Fact]
    public void CompactionPresenter_LocalizesSavingsAndDecimalSeparator()
    {
        var entry = new ChatTimelineItem("compaction-1", ChatTimelineItemKind.Status, "Compacted");
        var metadata = new Dictionary<string, ChatEntryMetadata>
        {
            [entry.Id] = new(null, null, OpenClawKind: "compaction",
                CompactionTokensBefore: 182340, CompactionTokensAfter: 24110),
        };
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var presentation = ChatCompactionPresenter.TryCreateForEntry(
                entry, metadata, "Contexte compacté", "{0} jetons économisés ({1} %)");
            Assert.NotNull(presentation);
            Assert.Equal("Contexte compacté, 158,2k jetons économisés (86,8 %)", presentation.AutomationName);
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
    }

    [Theory]
    [InlineData(ChatTimelineItemKind.Status, "status")]
    [InlineData(ChatTimelineItemKind.Assistant, "compaction")]
    public void CompactionPresenter_RejectsEntriesOutsideStructuredCompactionContract(
        ChatTimelineItemKind kind,
        string openClawKind)
    {
        var entry = new ChatTimelineItem("entry-1", kind, "Text");
        var metadata = new Dictionary<string, ChatEntryMetadata>
        {
            [entry.Id] = new(Timestamp: null, Model: null, OpenClawKind: openClawKind),
        };

        Assert.Null(ChatCompactionPresenter.TryCreateForEntry(entry, metadata));
    }

    [Theory]
    [InlineData("/new worktree", false)]
    [InlineData("/reset model", false)]
    [InlineData("/compact now", false)]
    [InlineData("/new", true)]
    public void LifecycleCommandParser_LeavesArgumentsAndAttachmentsForChatSend(
        string text,
        bool hasAttachments)
    {
        Assert.False(ChatLifecycleCommandParser.TryParse(text, hasAttachments, out _));
    }

    [Fact]
    public void LifecycleSelectionPolicy_PreservesPendingCreatedSession()
    {
        Assert.Equal(
            "agent:main:new-session",
            ChatLifecycleSelectionPolicy.RetainPendingForSelection(
                "agent:main:new-session",
                "agent:main:new-session"));
        Assert.Null(ChatLifecycleSelectionPolicy.RetainPendingForSelection(
            "agent:main:new-session",
            "agent:main:other-session"));
        Assert.False(ChatLifecycleSelectionPolicy.ShouldFallback(
            "agent:main:new-session",
            "agent:main:new-session",
            "main"));
        Assert.True(ChatLifecycleSelectionPolicy.ShouldFallback(
            "missing-session",
            pendingSelectedId: null,
            fallbackThreadId: "main"));
    }

    [Fact]
    public void LifecycleSelectionPolicy_PendingSurvivesStaleSnapshotWithoutSession()
    {
        // When /new creates a session and sets pendingSelectedId, a stale
        // snapshot (sessions.list response from before creation) should NOT
        // fall back to the default thread while the pending is active.
        Assert.False(ChatLifecycleSelectionPolicy.ShouldFallback(
            staleSelectedId: "agent:main:new-session",
            pendingSelectedId: "agent:main:new-session",
            fallbackThreadId: "main"));

        // RetainPendingForSelection returns the pending key when the
        // selected state matches, keeping it active until the real session
        // appears in the next snapshot.
        Assert.Equal(
            "agent:main:new-session",
            ChatLifecycleSelectionPolicy.RetainPendingForSelection(
                "agent:main:new-session",
                "agent:main:new-session"));
    }

    [Fact]
    public void AuthoritativeReload_PreservesMetadataLessAndPostRequestEntries()
    {
        var requestStartedAt = DateTimeOffset.UtcNow;

        Assert.True(OpenClawChatDataProvider.ShouldPreserveLiveEntryDuringAuthoritativeReload(
            metadata: null,
            maxHistorySequence: 10,
            requestStartedAt));
        Assert.True(OpenClawChatDataProvider.ShouldPreserveLiveEntryDuringAuthoritativeReload(
            new ChatEntryMetadata(requestStartedAt.AddMilliseconds(1), Model: null),
            maxHistorySequence: 10,
            requestStartedAt));
        Assert.False(OpenClawChatDataProvider.ShouldPreserveLiveEntryDuringAuthoritativeReload(
            new ChatEntryMetadata(
                requestStartedAt.AddSeconds(-1),
                Model: null,
                OpenClawSeq: 10),
            maxHistorySequence: 10,
            requestStartedAt));
    }

    [Fact]
    public void AuthoritativeReload_PreservesNoSeqEntryEvenWithRemoteTimestampSkew()
    {
        var requestStartedAt = DateTimeOffset.UtcNow;

        // Entry with no seq and a remote timestamp before the local request start
        // (gateway clock behind local clock) must be preserved because history
        // coverage cannot be determined without a sequence number.
        Assert.True(OpenClawChatDataProvider.ShouldPreserveLiveEntryDuringAuthoritativeReload(
            new ChatEntryMetadata(
                requestStartedAt.AddSeconds(-5),
                Model: null,
                OpenClawSeq: null),
            maxHistorySequence: 10,
            requestStartedAt));

        // Entry WITH seq at or below max AND remote timestamp before request
        // start is safely covered by history and should be dropped.
        Assert.False(OpenClawChatDataProvider.ShouldPreserveLiveEntryDuringAuthoritativeReload(
            new ChatEntryMetadata(
                requestStartedAt.AddSeconds(-5),
                Model: null,
                OpenClawSeq: 9),
            maxHistorySequence: 10,
            requestStartedAt));
    }

    [Fact]
    public async Task HistoryInFlightRun_HydratesWorkingStateProgressAndBufferedText()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-42).ToUnixTimeMilliseconds();
        bridge.HistoryBehavior = key => Task.FromResult(InFlightHistory(key, "run-1", startedAt));

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);

            var timeline = (await provider.LoadAsync()).Timelines["main"];
            Assert.True(timeline.TurnActive);
            Assert.Equal(startedAt, timeline.TurnStartedAt?.ToUnixTimeMilliseconds());
            Assert.Equal(
                [ChatTimelineItemKind.User, ChatTimelineItemKind.ToolCall, ChatTimelineItemKind.Assistant],
                timeline.Entries.Select(entry => entry.Kind).ToArray());
            Assert.Equal("Checking the build", timeline.Entries[^1].Text);

            await provider.StopResponseAsync("main");
            Assert.Equal(["run-1"], bridge.AbortedRunIds);
        }
    }

    [Fact]
    public async Task HistoryInFlightRun_LiveRunWinsAndLifecycleEndSettlesAdoptedRun()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        bridge.HistoryBehavior = key => Task.FromResult(InFlightHistory(key, "stale-run", startedAtMs: null));

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "live-run"));
            await provider.LoadHistoryAsync("main", force: true);

            var timeline = (await provider.LoadAsync()).Timelines["main"];
            Assert.DoesNotContain(timeline.Entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall);
            Assert.DoesNotContain(timeline.Entries, entry => entry.Text == "Checking the build");
        }

        (bridge, provider, _, _) = CreateProvider([MainSession()]);
        bridge.HistoryBehavior = key => Task.FromResult(InFlightHistory(key, "run-2", startedAtMs: null));
        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
            Assert.True((await provider.LoadAsync()).Timelines["main"].TurnActive);

            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-2"));
            Assert.False((await provider.LoadAsync()).Timelines["main"].TurnActive);
        }
    }

    private static ChatHistoryInfo InFlightHistory(string? key, string runId, long? startedAtMs) => new()
    {
        SessionKey = key ?? "",
        Messages =
        [
            new ChatMessageInfo { SessionKey = key ?? "", Role = "user", Text = "Build it", OpenClawSeq = 1 },
        ],
        InFlightRun = new ChatInFlightRunInfo
        {
            RunId = runId,
            Text = "Checking the build",
            StartedAtMs = startedAtMs,
            Events =
            [
                MakeAgentEvent(
                    "tool",
                    """{"phase":"start","name":"exec","toolCallId":"call-1","args":{"command":"dotnet build"}}""",
                    key ?? "main",
                    runId),
            ],
        },
    };

    [Fact]
    public async Task CheckpointRestoreReplacement_DropsArchivedEntriesFromLoadedTimeline()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var historyCall = 0;
        bridge.HistoryBehavior = key =>
        {
            historyCall++;
            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = key ?? "",
                Messages = historyCall == 1
                    ?
                    [
                        new ChatMessageInfo
                        {
                            SessionKey = key ?? "",
                            Role = "user",
                            Text = "Before checkpoint",
                            OpenClawSeq = 1,
                        },
                        new ChatMessageInfo
                        {
                            SessionKey = key ?? "",
                            Role = "assistant",
                            Text = "Archived after restore",
                            OpenClawSeq = 2,
                        },
                    ]
                    :
                    [
                        new ChatMessageInfo
                        {
                            SessionKey = key ?? "",
                            Role = "user",
                            Text = "Before checkpoint",
                            OpenClawSeq = 1,
                        },
                    ],
            });
        };

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
            Assert.Contains(
                (await provider.LoadAsync()).Timelines["main"].Entries,
                entry => entry.Text == "Archived after restore");

            await provider.ReplaceHistoryAfterCheckpointRestoreAsync("main");

            var timeline = (await provider.LoadAsync()).Timelines["main"];
            Assert.Contains(timeline.Entries, entry => entry.Text == "Before checkpoint");
            Assert.DoesNotContain(timeline.Entries, entry => entry.Text == "Archived after restore");
            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
        }
    }

    [Fact]
    public async Task CheckpointRestoreReplacement_InvalidatesInflightHistoryAndPreservesNewLiveEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        var staleHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var restoredHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = _ =>
            bridge.RequestedHistoryKeys.Count == 1
                ? staleHistory.Task
                : restoredHistory.Task;

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var staleLoad = provider.LoadHistoryAsync("main", force: true);

            await provider.ReplaceHistoryAfterCheckpointRestoreAsync("main");
            Assert.Single(bridge.RequestedHistoryKeys);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "New after restore",
                OpenClawSeq = 3,
            });
            staleHistory.SetResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages =
                [
                    new ChatMessageInfo
                    {
                        SessionKey = "main",
                        Role = "user",
                        Text = "Before checkpoint",
                        OpenClawSeq = 1,
                    },
                    new ChatMessageInfo
                    {
                        SessionKey = "main",
                        Role = "assistant",
                        Text = "Archived after restore",
                        OpenClawSeq = 2,
                    },
                ],
            });
            await staleLoad;
            await WaitForConditionAsync(() => bridge.RequestedHistoryKeys.Count == 2);

            restoredHistory.SetResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages =
                [
                    new ChatMessageInfo
                    {
                        SessionKey = "main",
                        Role = "user",
                        Text = "Before checkpoint",
                        OpenClawSeq = 1,
                    },
                ],
            });
            await WaitForConditionAsync(() =>
                snapshots.Count > 0 &&
                snapshots[^1].Timelines["main"].HistoryLoaded);

            var timeline = snapshots[^1].Timelines["main"];
            Assert.Contains(timeline.Entries, entry => entry.Text == "Before checkpoint");
            Assert.Contains(timeline.Entries, entry => entry.Text == "New after restore");
            Assert.DoesNotContain(timeline.Entries, entry => entry.Text == "Archived after restore");
        }
    }

    [Fact]
    public async Task CheckpointRestoreReplacement_SuppressesStaleFailureNotificationAndRetry()
    {
        var posted = new Queue<Action>();
        Func<Task>? scheduledRetry = null;
        var (bridge, provider, _, notifications) = CreateProvider(
            [MainSession()],
            historyRetryScheduler: (_, _, retry) =>
            {
                scheduledRetry = retry;
                return Task.CompletedTask;
            },
            post: posted.Enqueue);
        bridge.HistoryBehavior = key =>
            bridge.RequestedHistoryKeys.Count == 1
                ? Task.FromException<ChatHistoryInfo>(new IOException("stale failure"))
                : Task.FromResult(new ChatHistoryInfo
                {
                    SessionKey = key ?? "",
                    Messages =
                    [
                        new ChatMessageInfo
                        {
                            SessionKey = key ?? "",
                            Role = "user",
                            Text = "Before checkpoint",
                            OpenClawSeq = 1,
                        },
                    ],
                });

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            posted.Clear();

            await provider.LoadHistoryAsync("main", force: true);
            var staleNotification = Assert.Single(posted);
            Assert.NotNull(scheduledRetry);

            await provider.ReplaceHistoryAfterCheckpointRestoreAsync("main");
            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);

            staleNotification();
            Assert.Empty(notifications);

            await scheduledRetry!();
            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
        }
    }

    [Fact]
    public async Task LoadAgentIdentity_RequestsSelectedGatewayIdentityAndProjectsImage()
    {
        var (bridge, provider, _, _) = CreateProvider();
        bridge.AgentIdentityBehavior = agentId =>
        {
            using var response = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                agentId,
                name = "Research assistant",
                avatar = "data:image/png;base64,AQID",
                emoji = "✨"
            }));
            return Task.FromResult(response.RootElement.Clone());
        };

        await using (provider)
        {
            var identity = await provider.LoadAgentIdentityAsync("research");

            Assert.Equal(["research"], bridge.RequestedAgentIdentityIds);
            Assert.Equal("research", identity?.AgentId);
            Assert.Equal("Research assistant", identity?.DisplayName);
            Assert.Equal("data:image/png;base64,AQID", identity?.AvatarUrl);
            Assert.Equal("✨", identity?.Emoji);
        }
    }

    [Fact]
    public async Task LifecycleCommandDispatcher_NewCreatesChildWithoutFallbackMutation()
    {
        var bridge = new FakeBridge();
        var dispatcher = new ChatLifecycleCommandDispatcher(bridge);

        var result = await dispatcher.ExecuteAsync("agent:main:main", ChatLifecycleCommandKind.New);

        Assert.True(result.Succeeded);
        Assert.Equal("agent:main:new-session", result.NewSessionKey);
        var request = Assert.Single(bridge.CreateSessionRequests);
        Assert.Equal("agent:main:main", request.ParentSessionKey);
        Assert.True(request.EmitCommandHooks);
        Assert.Equal(false, request.SucceedsParent);
    }

    [Fact]
    public async Task CreateDefaultDraftSession_DoesNotRequireUnsupportedAgentRoster()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using (provider)
        {
            var result = await provider.CreateDefaultDraftSessionAsync(CancellationToken.None);

            Assert.True(result.Ok);
            var request = Assert.Single(bridge.CreateSessionRequests);
            Assert.Null(request.AgentId);
            Assert.False(request.EmitCommandHooks);
        }
    }

    [Fact]
    public async Task CreateDraftSession_PreservesSelectedAgentWithoutPlacementCatalog()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using (provider)
        {
            var result = await provider.CreateDraftSessionAsync("research", CancellationToken.None);

            Assert.True(result.Ok);
            var request = Assert.Single(bridge.CreateSessionRequests);
            Assert.Equal("research", request.AgentId);
            Assert.False(request.EmitCommandHooks);
        }
    }

    [Fact]
    public void LifecycleCommandExecutionPolicy_OnlyQueuesCompact()
    {
        Assert.False(ChatLifecycleCommandExecutionPolicy.ShouldQueue(ChatLifecycleCommandKind.New));
        Assert.False(ChatLifecycleCommandExecutionPolicy.ShouldQueue(ChatLifecycleCommandKind.Reset));
        Assert.True(ChatLifecycleCommandExecutionPolicy.ShouldQueue(ChatLifecycleCommandKind.Compact));
    }

    [Fact]
    public async Task LifecycleCommandProvider_CompactRefreshesHistoryWithoutChatSend()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "Old context",
                State = "final",
                OpenClawSeq = 1
            });
            bridge.HistoryBehavior = key => Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = key ?? "",
                Messages =
                [
                    new ChatMessageInfo
                    {
                        SessionKey = key ?? "",
                        Role = "system",
                        Text = "Context compacted",
                        OpenClawKind = "compaction",
                        OpenClawSeq = 2
                    }
                ]
            });

            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.Compact);

            Assert.True(result.Succeeded);
            Assert.Equal(["main"], bridge.ModelCompactSessionKeys);
            Assert.Empty(bridge.CompactSessionKeys);
            Assert.Equal(["main"], bridge.RequestedHistoryKeys);
            Assert.Empty(bridge.SentMessages);
            var timeline = (await provider.LoadAsync()).Timelines["main"];
            var compactedEntry = Assert.Single(timeline.Entries);
            Assert.Equal(ChatTimelineItemKind.Status, compactedEntry.Kind);
        }
    }

    [Fact]
    public async Task LifecycleCommandProvider_NewFailureReconcilesSessions()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        bridge.CreateSessionResult = new SessionCreateResult
        {
            Ok = false,
            Error = "creation timed out"
        };

        await using (provider)
        {
            await provider.LoadAsync();
            var countBefore = bridge.RequestSessionsCallCount;

            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.New);

            Assert.False(result.Succeeded);
            Assert.Equal(countBefore + 1, bridge.RequestSessionsCallCount);
        }
    }

    [Fact]
    public async Task LifecycleCommandProvider_NewLeavesOriginalRunAndQueueUntouched()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.SendMessageAsync("main", "first");
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
            var dispatcher = new Presentation.RecordingUiDispatcher();
            using var temp = new OpenClaw.TestSupport.TempDirectory();
            using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
            using var composer = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore()).Create(
                provider, new ChatComposerHostActions(null, null, null, null, null), initialSpeakerMuted: false);
            composer.ApplyInputs(new ChatComposerInputs(
                "connected", true, snapshots[^1].Threads.Single(thread => thread.Id == "main"),
                [], null, true, [], null, false));
            composer.ViewModel.SetDraft("second");
            var queuedSend = composer.Controller.SendAsync();

            Assert.True(queuedSend.IsCompletedSuccessfully);
            Assert.True(await queuedSend);
            Assert.Empty(composer.ViewModel.Draft);
            Assert.False(composer.ViewModel.IsSending);

            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.New);

            Assert.True(result.Succeeded);
            Assert.Equal("agent:main:new-session", result.NewSessionKey);
            Assert.Empty(bridge.AbortedRunIds);
            Assert.Collection(
                GetQueuedMessages(snapshots[^1], "main"),
                queued => Assert.Equal("second", queued.Text));

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "first response",
                State = "final"
            });
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

            await WaitForConditionAsync(() => bridge.SentMessages.Count == 2);
            Assert.Equal(["first", "second"], bridge.SentMessages);
        }
    }

    [Fact]
    public async Task LifecycleCommandProvider_ResetImmediatelyClearsQueueAndAbortsActiveRun()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.SendMessageAsync("main", "first");
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
            await provider.SendMessageAsync("main", "second");

            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.Reset);

            Assert.True(result.Succeeded);
            Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
            Assert.Empty((await provider.LoadAsync()).Timelines["main"].Entries);
            await WaitForConditionAsync(() => bridge.AbortedRunIds.Contains("run-1"));
            Assert.Equal(["first"], bridge.SentMessages);
        }
    }

    [Fact]
    public async Task EnqueueCompactCommandAsync_WhenIdleStartsWithoutChatSend()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        var compactCompletion = new TaskCompletionSource<SessionCompactResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.CompactSessionBehavior = _ => compactCompletion.Task;

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);

            Assert.True(await provider.EnqueueCompactCommandAsync("main"));

            await WaitForConditionAsync(() => bridge.ModelCompactSessionKeys.Count == 1);
            var queued = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
            Assert.Equal("/compact", queued.Text);
            Assert.Equal(ChatQueuedMessageSendState.Sending, queued.SendState);
            Assert.Empty(bridge.SentMessages);

            await provider.SendMessageAsync("main", "after compact");
            Assert.Empty(bridge.SentMessages);

            compactCompletion.SetResult(new SessionCompactResult
            {
                Ok = true,
                Key = "main",
                Compacted = true
            });
            await WaitForConditionAsync(() => bridge.SentMessages.Count == 1);
            Assert.Equal(["after compact"], bridge.SentMessages);
        }
    }

    [Fact]
    public async Task EnqueueCompactCommandAsync_WaitsBehindEarlierMessagesWithoutChatSend()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        var compactCompletion = new TaskCompletionSource<SessionCompactResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.CompactSessionBehavior = _ => compactCompletion.Task;

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            snapshots.Clear();

            await provider.SendMessageAsync("main", "first");
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
            await provider.SendMessageAsync("main", "second");
            Assert.True(await provider.EnqueueCompactCommandAsync("main"));
            await provider.SendMessageAsync("main", "third");

            Assert.Empty(bridge.ModelCompactSessionKeys);
            Assert.Collection(
                GetQueuedMessages(snapshots[^1], "main"),
                queued => Assert.Equal("second", queued.Text),
                queued => Assert.Equal("/compact", queued.Text),
                queued => Assert.Equal("third", queued.Text));

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "first response",
                State = "final"
            });
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

            await WaitForConditionAsync(() => bridge.SentMessages.Count == 2);
            Assert.Empty(bridge.ModelCompactSessionKeys);

            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "second response",
                State = "final"
            });
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-2"));

            await WaitForConditionAsync(() => bridge.ModelCompactSessionKeys.Count == 1);
            Assert.Equal(["first", "second"], bridge.SentMessages);
            Assert.Collection(
                GetQueuedMessages(snapshots[^1], "main"),
                queued =>
                {
                    Assert.Equal("/compact", queued.Text);
                    Assert.Equal(ChatQueuedMessageSendState.Sending, queued.SendState);
                },
                queued => Assert.Equal("third", queued.Text));

            compactCompletion.SetResult(new SessionCompactResult
            {
                Ok = true,
                Key = "main",
                Compacted = true
            });

            await WaitForConditionAsync(() => bridge.SentMessages.Count == 3);
            await WaitForConditionAsync(() => GetQueuedMessages(snapshots[^1], "main").Count == 0);
            Assert.Equal(["first", "second", "third"], bridge.SentMessages);
            Assert.Equal(["main"], bridge.ModelCompactSessionKeys);
            Assert.DoesNotContain(
                snapshots[^1].Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "/compact");
        }
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_RemovesPendingCompactCommand()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.SendMessageAsync("main", "first");
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
            await provider.EnqueueCompactCommandAsync("main");
            var compact = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));

            Assert.True(await provider.CancelQueuedMessageAsync("main", compact.Id));

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "done",
                State = "final"
            });
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
            await Task.Delay(50);

            Assert.Empty(bridge.ModelCompactSessionKeys);
            Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        }
    }

    [Fact]
    public async Task EnqueueCompactCommandAsync_FailureDoesNotBlockLaterMessage()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.CompactSessionResult = new SessionCompactResult
        {
            Ok = false,
            Key = "main",
            Error = "compaction unavailable"
        };

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.SendMessageAsync("main", "first");
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
            await provider.EnqueueCompactCommandAsync("main");
            await provider.SendMessageAsync("main", "second");

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "first response",
                State = "final"
            });
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

            await WaitForConditionAsync(() => bridge.SentMessages.Count == 2);
            Assert.Equal(["first", "second"], bridge.SentMessages);
            Assert.Contains(
                GetQueuedMessages(snapshots[^1], "main"),
                queued =>
                    queued.Text == "/compact" &&
                    queued.SendState == ChatQueuedMessageSendState.Failed &&
                    queued.ErrorText == "compaction unavailable");
        }
    }

    [Fact]
    public async Task LifecycleCommandProvider_ResetSupersedesInflightQueuedCompact()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        var compactCompletion = new TaskCompletionSource<SessionCompactResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.CompactSessionBehavior = _ => compactCompletion.Task;

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RequestedHistoryKeys.Clear();
            await provider.EnqueueCompactCommandAsync("main");
            await WaitForConditionAsync(() => bridge.ModelCompactSessionKeys.Count == 1);

            var reset = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.Reset);

            Assert.True(reset.Succeeded);
            Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
            compactCompletion.SetResult(new SessionCompactResult
            {
                Ok = true,
                Key = "main",
                Compacted = true
            });
            await Task.Delay(50);

            Assert.Empty(bridge.RequestedHistoryKeys);
            Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        }
    }

    [Fact]
    public async Task CompactCompletion_QueuesAuthoritativeReloadBehindInflightHistory()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var staleHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = key =>
            bridge.RequestedHistoryKeys.Count == 1
                ? staleHistory.Task
                : Task.FromResult(new ChatHistoryInfo
                {
                    SessionKey = key ?? "",
                    Messages =
                    [
                        new ChatMessageInfo
                        {
                            SessionKey = key ?? "",
                            Role = "system",
                            Text = "Context compacted",
                            OpenClawKind = "compaction",
                            OpenClawSeq = 2
                        }
                    ]
                });

        await using (provider)
        {
            var initialLoad = provider.LoadHistoryAsync("main", force: true);
            await provider.LoadHistoryAsync("main", force: true);
            await provider.ExecuteLifecycleCommandAsync("main", ChatLifecycleCommandKind.Compact);
            Assert.Single(bridge.RequestedHistoryKeys);

            staleHistory.SetResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages =
                [
                    new ChatMessageInfo
                    {
                        SessionKey = "main",
                        Role = "user",
                        Text = "Stale context",
                        OpenClawSeq = 1
                    }
                ]
            });
            await initialLoad;

            for (var attempt = 0; attempt < 20 && bridge.RequestedHistoryKeys.Count < 2; attempt++)
                await Task.Delay(10);

            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
            var timeline = (await provider.LoadAsync()).Timelines["main"];
            var compactedEntry = Assert.Single(timeline.Entries);
            Assert.Equal(ChatTimelineItemKind.Status, compactedEntry.Kind);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CoalescedReload_DoesNotCrossResetGeneration(bool authoritative)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var staleHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = _ => staleHistory.Task;

        await using (provider)
        {
            var initialLoad = provider.LoadHistoryAsync("main", force: true);
            await provider.LoadHistoryAsync(
                "main",
                force: true,
                authoritative: authoritative);
            await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.Reset);

            staleHistory.SetResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages =
                [
                    new ChatMessageInfo
                    {
                        SessionKey = "main",
                        Role = "user",
                        Text = "must stay cleared",
                    }
                ],
            });
            await initialLoad;
            await Task.Delay(50);

            Assert.Single(bridge.RequestedHistoryKeys);
            Assert.Empty((await provider.LoadAsync()).Timelines["main"].Entries);
        }
    }

    [Fact]
    public async Task CompactAuthoritativeReload_RetriesAfterTransientFailureWhenHistoryWasLoaded()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var historyCall = 0;
        bridge.HistoryBehavior = key =>
        {
            historyCall++;
            if (historyCall == 2)
                return Task.FromException<ChatHistoryInfo>(new IOException("transient"));

            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = key ?? "",
                Messages =
                [
                    new ChatMessageInfo
                    {
                        SessionKey = key ?? "",
                        Role = historyCall == 1 ? "user" : "system",
                        Text = historyCall == 1 ? "Old context" : "Context compacted",
                        OpenClawKind = historyCall == 1 ? null : "compaction",
                        OpenClawSeq = historyCall
                    }
                ]
            });
        };

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
            var compacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, ChatDataChangedEventArgs args)
            {
                if (args.Snapshot.Timelines.TryGetValue("main", out var timeline) &&
                    timeline.Entries is [{ Kind: ChatTimelineItemKind.Status }])
                    compacted.TrySetResult();
            }

            provider.Changed += OnChanged;
            try
            {
                var result = await provider.ExecuteLifecycleCommandAsync(
                    "main",
                    ChatLifecycleCommandKind.Compact);

                Assert.True(result.Succeeded);
                // Request admission precedes committing and publishing the retried history.
                await compacted.Task.WaitAsync(TimeSpan.FromSeconds(4));

                Assert.Equal(3, bridge.RequestedHistoryKeys.Count);
                var timeline = (await provider.LoadAsync()).Timelines["main"];
                var compactedEntry = Assert.Single(timeline.Entries);
                Assert.Equal(ChatTimelineItemKind.Status, compactedEntry.Kind);
            }
            finally
            {
                provider.Changed -= OnChanged;
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleGenerationReload_DoesNotReloadInNewGeneration(bool authoritative)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var staleHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var freshHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = key =>
        {
            return bridge.RequestedHistoryKeys.Count switch
            {
                1 => staleHistory.Task,
                2 => freshHistory.Task,
                _ => Task.FromResult(new ChatHistoryInfo { SessionKey = key ?? "" }),
            };
        };

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var staleLoad = provider.LoadHistoryAsync("main", force: true);
            await provider.LoadHistoryAsync("main", force: true, authoritative: authoritative);
            Assert.Single(bridge.RequestedHistoryKeys);

            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.RaiseStatus(ConnectionStatus.Connected);
            staleHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
            await staleLoad;

            Assert.Single(bridge.RequestedHistoryKeys);

            var freshLoad = provider.LoadHistoryAsync(
                "main",
                force: true,
                authoritative: true);
            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
            freshHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
            await freshLoad;

            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ForcedHistoryReload_WhileLoadIsInFlight_RunsAfterThatLoad(int reloadCount)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var firstHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = key =>
            bridge.RequestedHistoryKeys.Count == 1
                ? firstHistory.Task
                : Task.FromResult(new ChatHistoryInfo
                {
                    SessionKey = key ?? "",
                    Messages =
                    [
                        new ChatMessageInfo { Role = "user", Text = "Fresh history" },
                    ],
                });

        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var firstLoad = provider.LoadHistoryAsync("main", force: true);
            await WaitForConditionAsync(() => bridge.RequestedHistoryKeys.Count == 1);
            Assert.Single(bridge.RequestedHistoryKeys);

            for (var i = 0; i < reloadCount; i++)
                await provider.LoadHistoryAsync("main", force: true);
            Assert.Single(bridge.RequestedHistoryKeys);

            firstHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
            await firstLoad;
            await WaitForConditionAsync(() => bridge.RequestedHistoryKeys.Count == 2);

            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
            var timeline = (await provider.LoadAsync()).Timelines["main"];
            Assert.Equal("Fresh history", Assert.Single(timeline.Entries).Text);
        }
    }

    [Fact]
    public async Task ForcedHistoryReload_ResetBeforeLoaderCleanup_DoesNotAdoptNewGeneration()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var history = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = _ => history.Task;
        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var load = provider.LoadHistoryAsync("main", force: true);
            await provider.LoadHistoryAsync("main", force: true);
            var reset = GetConversationState(provider).ResetThread(
                "main", new ChatProjectionContext("main", HasHandshakeSnapshot: true));

            history.SetResult(new ChatHistoryInfo { SessionKey = "main" });
            await load;

            Assert.Single(bridge.RequestedHistoryKeys);
            GetHistoryLoader(provider).ApplyReset("main", reset.ResetGeneration);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForcedHistoryReload_ResetCleanupPreservesNewGenerationRequest(bool cleanupFirst)
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var history = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = key => bridge.RequestedHistoryKeys.Count == 1
            ? history.Task
            : Task.FromResult(new ChatHistoryInfo { SessionKey = key ?? "" });
        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var load = provider.LoadHistoryAsync("main", force: true);
            await provider.LoadHistoryAsync("main", force: true, authoritative: true);
            var reset = GetConversationState(provider).ResetThread(
                "main", new ChatProjectionContext("main", HasHandshakeSnapshot: true));
            await provider.LoadHistoryAsync("main", force: true);
            if (cleanupFirst)
                GetHistoryLoader(provider).ApplyReset("main", reset.ResetGeneration);

            history.SetResult(new ChatHistoryInfo { SessionKey = "main" });
            await load;

            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
            if (!cleanupFirst)
                GetHistoryLoader(provider).ApplyReset("main", reset.ResetGeneration);
        }
    }

    [Fact]
    public async Task ForcedHistoryReload_PreservesEarlierAuthoritativeRetry()
    {
        var retries = new List<Func<Task>>();
        var (bridge, provider, _, _) = CreateProvider(
            [MainSession()],
            historyRetryScheduler: (_, _, retry) =>
            {
                retries.Add(retry);
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = key => bridge.RequestedHistoryKeys.Count == 1
            ? Task.FromException<ChatHistoryInfo>(new IOException("history unavailable"))
            : Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = key ?? "",
                Messages = [new ChatMessageInfo { Role = "user", Text = "retained", OpenClawSeq = 2 }],
            });
        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true, authoritative: true);
            var retry = Assert.Single(retries);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "user", Text = "stale", OpenClawSeq = 1,
                Ts = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds(),
            });
            await provider.LoadHistoryAsync("main", force: true);
            Assert.Equal(2, (await provider.LoadAsync()).Timelines["main"].Entries.Count);

            await retry();

            Assert.Equal(3, bridge.RequestedHistoryKeys.Count);
            Assert.Equal("retained", Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries).Text);
        }
    }

    [Fact]
    public async Task ForcedHistoryReload_AfterSuccess_RetiresEarlierDelayedRetry()
    {
        var retries = new List<Func<Task>>();
        var (bridge, provider, _, _) = CreateProvider(
            [MainSession()],
            historyRetryScheduler: (_, _, retry) =>
            {
                retries.Add(retry);
                return Task.CompletedTask;
            });
        var history = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = key => bridge.RequestedHistoryKeys.Count == 1
            ? history.Task
            : Task.FromResult(new ChatHistoryInfo { SessionKey = key ?? "" });
        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var load = provider.LoadHistoryAsync("main", force: true);
            await provider.LoadHistoryAsync("main", force: true);
            history.SetException(new IOException("history unavailable"));
            await load;

            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
            Assert.Equal(0, GetHistoryRetryEntryCount(provider));
            await Assert.Single(retries)();
            Assert.Equal(2, bridge.RequestedHistoryKeys.Count);
        }
    }

    [Fact]
    public async Task ForcedHistoryReload_DisposeDiscardsPendingRequest()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        var history = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.HistoryBehavior = _ => history.Task;
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var load = provider.LoadHistoryAsync("main", force: true);
        await provider.LoadHistoryAsync("main", force: true);

        await provider.DisposeAsync();
        history.SetResult(new ChatHistoryInfo { SessionKey = "main" });
        await load;

        Assert.Single(bridge.RequestedHistoryKeys);
    }

    [Fact]
    public async Task LiveCompactionMessage_PreservesStructuredMetadata()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "system",
                Text = "Context compacted",
                State = "final",
                OpenClawKind = "compaction",
                CompactionTokensBefore = 42000,
                CompactionTokensAfter = 12000
            });

            var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
            var metadata = provider.GetEntryMetadata("main")[entry.Id];
            Assert.Equal("compaction", metadata.OpenClawKind);
            Assert.Equal(42000, metadata.CompactionTokensBefore);
            Assert.Equal(12000, metadata.CompactionTokensAfter);
        }
    }

    [Fact]
    public async Task LifecycleCommandProvider_NewRefreshesSessionsWithoutChatSend()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.New);

            Assert.True(result.Succeeded);
            Assert.Equal("agent:main:new-session", result.NewSessionKey);
            Assert.Equal(1, bridge.RequestSessionsCallCount);
            Assert.Empty(bridge.SentMessages);
        }
        Assert.Empty(bridge.ResetSessionKeys);
        Assert.Empty(bridge.SentMessages);
    }

    [Fact]
    public async Task LifecycleCommandDispatcher_UnsupportedNewPreservesCurrentSession()
    {
        var bridge = new FakeBridge
        {
            CreateSessionResult = new SessionCreateResult
            {
                Ok = false,
                IsSupported = false,
                Error = "unknown method"
            }
        };
        var dispatcher = new ChatLifecycleCommandDispatcher(bridge);

        var result = await dispatcher.ExecuteAsync("main", ChatLifecycleCommandKind.New);

        Assert.False(result.Succeeded);
        Assert.Null(result.NewSessionKey);
        Assert.Contains("does not support", result.Error);
        Assert.Empty(bridge.ResetSessionKeys);
        Assert.Empty(bridge.SentMessages);
    }

    [Fact]
    public async Task LifecycleCommandDispatcher_NewRejectsCurrentSessionKey()
    {
        var bridge = new FakeBridge
        {
            CreateSessionResult = new SessionCreateResult
            {
                Ok = true,
                Key = " main "
            }
        };
        var dispatcher = new ChatLifecycleCommandDispatcher(bridge);

        var result = await dispatcher.ExecuteAsync("main", ChatLifecycleCommandKind.New);

        Assert.False(result.Succeeded);
        Assert.Null(result.NewSessionKey);
        Assert.Contains("current session", result.Error);
        Assert.Empty(bridge.ResetSessionKeys);
        Assert.Empty(bridge.SentMessages);
    }

    [Fact]
    public async Task LifecycleCommandDispatcher_ResetAndCompactUseDirectRpcs()
    {
        var bridge = new FakeBridge();
        var dispatcher = new ChatLifecycleCommandDispatcher(bridge);

        var reset = await dispatcher.ExecuteAsync("main", ChatLifecycleCommandKind.Reset);
        var compact = await dispatcher.ExecuteAsync("main", ChatLifecycleCommandKind.Compact);

        Assert.True(reset.Succeeded);
        Assert.True(compact.Succeeded);
        Assert.Equal(["main"], bridge.ResetSessionKeys);
        Assert.Equal(["main"], bridge.ModelCompactSessionKeys);
        Assert.Empty(bridge.CompactSessionKeys);
        Assert.Empty(bridge.SentMessages);
    }

    [Fact]
    public async Task LifecycleCommandProvider_ResetFailurePreservesTranscriptAndSurfacesError()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        bridge.ResetSessionResult = new SessionResetResult
        {
            Ok = false,
            Key = "main",
            Reason = "active run",
            Error = "active run"
        };

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "Keep me",
                State = "final"
            });

            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.Reset);

            Assert.False(result.Succeeded);
            Assert.Equal(["main"], bridge.ResetSessionKeys);
            var entries = (await provider.LoadAsync()).Timelines["main"].Entries;
            Assert.Contains(entries, entry => entry.Text == "Keep me");
            Assert.Contains(entries, entry =>
                entry.Kind == ChatTimelineItemKind.Status &&
                entry.Text.Contains("active run", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task LifecycleCommandProvider_ResetSuccessClearsTranscriptAfterResponse()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "Clear me",
                State = "final"
            });

            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.Reset);

            Assert.True(result.Succeeded);
            Assert.Empty((await provider.LoadAsync()).Timelines["main"].Entries);
        }
    }

    [Fact]
    public async Task Telemetry_LocalSendAndLifecycle_EmitCorrelatedAllowlistedSpans()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "private-run", Status = "started" });

        await provider.SendMessageAsync("main", "private prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "private-run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "private response",
            State = "delta",
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "private-run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "private response",
            State = "final",
        });

        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        var send = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.SendSpanName);
        var wait = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.ResponseWaitSpanName);
        var receive = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.ResponseReceiveSpanName);
        Assert.Equal(turn.TraceId, send.TraceId);
        Assert.Equal(turn.SpanId, send.ParentSpanId);
        Assert.Equal(turn.TraceId, wait.TraceId);
        Assert.Equal(turn.SpanId, wait.ParentSpanId);
        Assert.Equal(turn.TraceId, receive.TraceId);
        Assert.Equal(turn.SpanId, receive.ParentSpanId);
        Assert.Equal("local", turn.GetTagItem(OpenClawTelemetryTagKey.Source.ToTelemetryName()));
        Assert.Equal("success", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("lifecycle_end", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        Assert.Equal("accepted", send.GetTagItem(ChatTelemetryTracker.AdmissionStatusTag));
        Assert.Equal("assistant", wait.GetTagItem(ChatTelemetryTracker.FirstOutputKindTag));
        Assert.Equal("assistant", receive.GetTagItem(ChatTelemetryTracker.FirstOutputKindTag));
        Assert.DoesNotContain(turn.Tags, tag => tag.Value?.Contains("private", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(send.Tags, tag => tag.Value?.Contains("private", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(wait.Tags, tag => tag.Value?.Contains("private", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(receive.Tags, tag => tag.Value?.Contains("private", StringComparison.Ordinal) == true);

        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_UnknownAdmissionStatus_MapsToOther()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "future_status" });

        await provider.SendMessageAsync("main", "prompt");

        var send = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.SendSpanName);
        Assert.Equal("other", send.GetTagItem(ChatTelemetryTracker.AdmissionStatusTag));
        await provider.DisposeAsync();
        Assert.DoesNotContain(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.ResponseWaitSpanName);
        Assert.DoesNotContain(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.ResponseReceiveSpanName);
    }

    [Fact]
    public async Task Telemetry_RemoteLifecycle_EmitsRemoteTurn()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run"));
        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"response"}""", runId: "remote-run"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "remote-run"));

        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal("remote", turn.GetTagItem(OpenClawTelemetryTagKey.Source.ToTelemetryName()));
        Assert.Equal("lifecycle_end", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.ResponseWaitSpanName);
        Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.ResponseReceiveSpanName);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_LoadHistory_EmitsBoundedHistorySpan()
    {
        using var activities = new ChatActivityCollector();
        var (_, provider, _, _) = CreateProvider(new[] { MainSession() });

        await provider.LoadHistoryAsync("main", force: true);

        var history = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.HistoryLoadSpanName);
        Assert.Equal("forced", history.GetTagItem(OpenClawTelemetryTagKey.Source.ToTelemetryName()));
        Assert.Equal("success", history.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal(
            ["openclaw.outcome", "openclaw.source"],
            history.Tags.Select(tag => tag.Key).Order().ToArray());
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_AbortIntent_CompletesTurnAsCanceled()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });

        await provider.SendMessageAsync("main", "prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        await provider.StopResponseAsync("main");

        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal("canceled", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("abort_requested", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_AbortBeforeLifecycleStart_DoesNotCreateRemoteTurn()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "started" });

        await provider.SendMessageAsync("main", "prompt");
        await provider.StopResponseAsync("main");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run"));

        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal("local", turn.GetTagItem(OpenClawTelemetryTagKey.Source.ToTelemetryName()));
        Assert.Equal("canceled", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("abort_requested", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_Disconnect_CompletesOutstandingTurn()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        bridge.RaiseStatus(ConnectionStatus.Disconnected);

        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal("canceled", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("disconnected", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_UncorrelatedTerminalEvents_AreDiagnosedWithoutGuessing()
    {
        using var activities = new ChatActivityCollector();
        using var metrics = new ChatMetricCollector();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        var snapshotsBeforeMismatchedTerminal = snapshots.Count;
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "different-run"));

        Assert.Equal(snapshotsBeforeMismatchedTerminal, snapshots.Count);
        Assert.DoesNotContain(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal(
            ["mismatched_run_id"],
            metrics.TagsFor(
                ChatTelemetryTracker.DroppedTerminalEventsMetricName,
                ChatTelemetryTracker.DroppedTerminalEventReasonTag));

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run"));
        Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_LifecycleTerminalWithoutRunId_PreservesActiveRunUntilExactTerminal()
    {
        using var activities = new ChatActivityCollector();
        using var metrics = new ChatMetricCollector();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "next-run", Status = "started" });
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        await provider.SendMessageAsync("main", "queued");
        var snapshotsBeforeMalformedTerminal = snapshots.Count;
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: null));

        Assert.Equal(snapshotsBeforeMalformedTerminal, snapshots.Count);
        Assert.Equal(["prompt"], bridge.SentMessages);
        Assert.DoesNotContain(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal(
            ["missing_run_id"],
            metrics.TagsFor(
                ChatTelemetryTracker.DroppedTerminalEventsMetricName,
                ChatTelemetryTracker.DroppedTerminalEventReasonTag));

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run"));
        Assert.True(SpinWait.SpinUntil(
            () => bridge.SentMessages.Count == 2,
            TimeSpan.FromSeconds(5)));
        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal("success", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("lifecycle_end", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        Assert.Equal(["prompt", "queued"], bridge.SentMessages);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_LegacyJobTerminalWithoutRunId_PreservesActiveRunUntilExactTerminal()
    {
        using var activities = new ChatActivityCollector();
        using var metrics = new ChatMetricCollector();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        var snapshotsBeforeMalformedTerminal = snapshots.Count;
        bridge.RaiseAgent(MakeAgentEvent("job", """{"state":"done"}""", runId: null));

        Assert.Equal(snapshotsBeforeMalformedTerminal, snapshots.Count);
        Assert.DoesNotContain(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal(
            ["missing_run_id"],
            metrics.TagsFor(
                ChatTelemetryTracker.DroppedTerminalEventsMetricName,
                ChatTelemetryTracker.DroppedTerminalEventReasonTag));

        bridge.RaiseAgent(MakeAgentEvent("job", """{"state":"done"}""", runId: "run"));
        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal("success", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("lifecycle_end", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_LifecycleTerminalWithoutRunId_RemainsEligibleForDisconnectCleanup()
    {
        using var activities = new ChatActivityCollector();
        using var metrics = new ChatMetricCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: null));

        Assert.DoesNotContain(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        bridge.RaiseStatus(ConnectionStatus.Disconnected);

        var turn = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        Assert.Equal("canceled", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("disconnected", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        Assert.Equal(
            ["missing_run_id"],
            metrics.TagsFor(
                ChatTelemetryTracker.DroppedTerminalEventsMetricName,
                ChatTelemetryTracker.DroppedTerminalEventReasonTag));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Telemetry_Reset_CompletesQueuedAndActiveTurns()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });

        await provider.SendMessageAsync("main", "active");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        await provider.SendMessageAsync("main", "queued");
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main",
        });

        var turns = activities.Stopped
            .Where(activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName)
            .ToArray();
        Assert.Equal(2, turns.Length);
        Assert.All(turns, turn =>
        {
            Assert.Equal("canceled", turn.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
            Assert.Equal("reset", turn.GetTagItem(OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        });
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LoadAsync_ReturnsSeededSessionsAsThreads()
    {
        var (_, provider, _, _) = CreateProvider(new[] { MainSession() });

        var snapshot = await provider.LoadAsync();

        Assert.Single(snapshot.Threads);
        Assert.Equal("main", snapshot.Threads[0].Id);
        Assert.Equal("Main session", snapshot.Threads[0].Title);
        Assert.Equal("main", snapshot.DefaultThreadId);
        Assert.True(snapshot.Timelines.ContainsKey("main"));
    }

    [Fact]
    public async Task LoadAsync_MapsRunLivenessWithoutEndingReusableThreads()
    {
        var sessions = new[]
        {
            new SessionInfo
            {
                Key = "done",
                DisplayName = "Done",
                Status = "done",
                HasActiveRun = false,
                CurrentActivity = "stale run detail",
            },
            new SessionInfo { Key = "killed", DisplayName = "Killed", Status = "killed" },
            new SessionInfo
            {
                Key = "aborted",
                DisplayName = "Aborted",
                Status = "done",
                AbortedLastRun = true,
            },
            new SessionInfo { Key = "unknown", DisplayName = "Unknown", Status = "unknown" },
        };
        var (_, provider, _, _) = CreateProvider(sessions);

        var snapshot = await provider.LoadAsync();

        Assert.Equal(
            ChatThreadStatus.Created,
            Assert.Single(snapshot.Threads, thread => thread.Id == "done").Status);
        Assert.Equal(
            ChatThreadStatus.Created,
            Assert.Single(snapshot.Threads, thread => thread.Id == "killed").Status);
        Assert.Equal(
            ChatThreadStatus.Created,
            Assert.Single(snapshot.Threads, thread => thread.Id == "aborted").Status);
        Assert.Equal(
            ChatThreadStatus.Created,
            Assert.Single(snapshot.Threads, thread => thread.Id == "unknown").Status);
        Assert.Equal(
            ChatActivity.Idle,
            Assert.Single(snapshot.Threads, thread => thread.Id == "done").Activity);
    }

    [Fact]
    public async Task LoadAsync_DistinguishesDuplicateMultiSegmentSessionTitles()
    {
        var sessions = new[]
        {
            new SessionInfo { Key = "agent:main:subagent:uuid-b", DisplayName = "Research" },
            new SessionInfo { Key = "agent:main:subagent:uuid-a", DisplayName = "Research" },
        };
        var (_, provider, _, _) = CreateProvider(sessions);

        var snapshot = await provider.LoadAsync();

        Assert.Equal(2, snapshot.Threads.Select(thread => thread.Title)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("agent:main:subagent:uuid-b", snapshot.Threads[0].Id);
        Assert.Equal("agent:main:subagent:uuid-a", snapshot.Threads[1].Id);
        Assert.All(snapshot.Threads, thread => Assert.True(thread.IsBackground));
        Assert.All(snapshot.Threads, thread => Assert.Equal("main", thread.AgentId));
    }

    [Fact]
    public async Task LoadAsync_PreservesRawKeyAsIdWithFlattenedClassification()
    {
        // Gateway keys must round-trip untouched: the resolver only derives display fields.
        var rawKey = "agent:main:tui-847241c7-3f9a-4a2b-b123-abcdef123456";
        var sessions = new[]
        {
            new SessionInfo
            {
                Key = rawKey,
                Classification = "tui",
                AgentId = "main",
            },
        };
        var (_, provider, _, _) = CreateProvider(sessions);
        var snapshot = await provider.LoadAsync();

        Assert.Equal(rawKey, snapshot.Threads[0].Id);
        Assert.Equal("Terminal session", snapshot.Threads[0].Title);
    }

    [Theory]
    [InlineData("agent:main:dashboard:chat", null, false)]
    [InlineData("agent:main:telegram:direct:123", null, true)]
    [InlineData("agent:main:slack:channel:123:thread:456", null, true)]
    [InlineData("opaque-key", "Group", true)]
    public async Task LoadAsync_ProjectsRecentChatVisibility(string key, string? classification, bool isChannel)
    {
        var (_, provider, _, _) = CreateProvider(
        [
            new SessionInfo { Key = key, Classification = classification, Archived = true, TotalTokens = 10 },
        ]);

        var thread = Assert.Single((await provider.LoadAsync()).Threads);

        Assert.True(thread.IsArchived);
        Assert.Equal(isChannel, thread.IsChannelSession);
    }

    [Fact]
    public async Task LoadAsync_RunLivenessAndBackgroundFiltering_ComposesCorrectly()
    {
        // Verifies the full filtering pipeline: only live runs get Status=Running,
        // ready sessions stay selectable, and background sessions get IsBackground=true.
        var sessions = new[]
        {
            new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" },
            new SessionInfo { Key = "agent:main:cron:daily", Status = "completed" },
            new SessionInfo { Key = "agent:main:explicit:task", Status = "done" },
            new SessionInfo { Key = "agent:main:hook:pr-check", Status = "active" },
        };
        var (_, provider, _, _) = CreateProvider(sessions);
        var snapshot = await provider.LoadAsync();

        var main = Assert.Single(snapshot.Threads, t => t.Id == "agent:main:main");
        Assert.Equal(ChatThreadStatus.Running, main.Status);
        Assert.False(main.IsBackground);

        var cron = Assert.Single(snapshot.Threads, t => t.Id == "agent:main:cron:daily");
        Assert.Equal(ChatThreadStatus.Created, cron.Status);
        Assert.True(cron.IsBackground);

        var task = Assert.Single(snapshot.Threads, t => t.Id == "agent:main:explicit:task");
        Assert.Equal(ChatThreadStatus.Created, task.Status);
        Assert.False(task.IsBackground);

        var hook = Assert.Single(snapshot.Threads, t => t.Id == "agent:main:hook:pr-check");
        Assert.Equal(ChatThreadStatus.Running, hook.Status);
        Assert.True(hook.IsBackground);
    }

    [Fact]
    public async Task LoadAsync_FlatAgentId_OverridesKeyParsing()
    {
        // A Gateway-provided agent id takes precedence over key parsing.
        var sessions = new[]
        {
            new SessionInfo
            {
                Key = "agent:main:explicit:work",
                Classification = "explicit",
                AgentId = "custom-agent",
            },
        };
        var (_, provider, _, _) = CreateProvider(sessions);
        var snapshot = await provider.LoadAsync();

        Assert.Equal("custom-agent", snapshot.Threads[0].AgentId);
    }

    [Fact]
    public async Task LoadAsync_CarriesSessionModelProviderToThreads()
    {
        var session = MainSession();
        session.Model = "gpt-5.4";
        session.Provider = "openrouter";
        var (_, provider, _, _) = CreateProvider(new[] { session });

        var snapshot = await provider.LoadAsync();

        Assert.Equal("gpt-5.4", snapshot.Threads[0].Model);
        Assert.Equal("openrouter", snapshot.Threads[0].ModelProvider);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OlderHistory_CoalescesPageAndRejectsDisconnect(bool disconnect, bool boundary)
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main", SessionId = "instance", HasMore = true, OlderCursor = boundary ? null : "opaque-old",
            Messages = [new() { Role = "assistant", Text = "Recent reply", Ts = 2000, OpenClawId = "recent" }],
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadHistoryAsync("main");
        var before = await provider.LoadAsync();
        var recent = Assert.Single(before.Timelines["main"].Entries);
        var older = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.OlderHistoryBehavior = _ => older.Task;
        var loading = provider.LoadOlderHistoryAsync("main");
        await provider.LoadOlderHistoryAsync("main");
        Assert.Equal(boundary ? new(null, "instance", "recent") : new ChatHistoryPageRequest("opaque-old", "instance"),
            Assert.Single(bridge.OlderHistoryRequests));
        if (disconnect)
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
        older.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main", SessionId = "instance",
            Messages = [new() { Role = "user", Text = "Older question", Ts = 1000, OpenClawId = "older" }],
        });
        await loading;
        var after = await provider.LoadAsync();
        var entries = after.Timelines["main"].Entries;
        Assert.Equal(disconnect ? ["Recent reply"] : ["Older question", "Recent reply"],
            entries.Select(entry => entry.Text).ToArray());
        Assert.Equal(recent.Id, entries.Last().Id);
        Assert.Equal(before.HistoryRevisions!["main"], after.HistoryRevisions!["main"]);
        Assert.Empty(after.OlderHistoryThreads!);
    }

    [Fact]
    public async Task OlderHistory_WindowResetPreservesCachedMessagesAndOffersReload()
    {
        using var data = new OpenClaw.TestSupport.TempDirectory();
        var (bridge, provider, _, notifications) = CreateProvider([MainSession()],
            toolMetaCachePath: data.Combine("tool-metadata.json"),
            attachmentMetaCachePath: data.Combine("attachment-metadata.json"),
            lastChatStatePath: data.Combine("last-state.json"));
        await using (provider)
        {
            bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main", SessionId = "instance", HasMore = true, OlderCursor = "expired",
                Messages = [new() { Role = "assistant", Text = "Cached reply", Ts = 2000, OpenClawId = "recent" }],
            });
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main");
            var before = await provider.LoadAsync();
            bridge.OlderHistoryBehavior = _ =>
            {
                using var json = JsonDocument.Parse("""{"sessionId":"instance","windowReset":true,"messages":[]}""");
                return Task.FromResult(ParseHistoryPayload(json.RootElement));
            };
            await provider.LoadOlderHistoryAsync("main");
            var after = await provider.LoadAsync();
            Assert.Equal(before.Timelines["main"].Entries, after.Timelines["main"].Entries);
            Assert.Equal(before.HistoryRevisions!["main"], after.HistoryRevisions!["main"]);
            Assert.Contains("main", after.FailedHistoryThreads!);
            Assert.DoesNotContain("main", after.OlderHistoryThreads!);
            Assert.Contains(notifications, notification => notification.Kind == ChatProviderNotificationKind.Error);

            bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main", SessionId = "instance", OlderCursor = "fresh",
                Messages = [new() { Role = "assistant", Text = "Cached reply", Ts = 2000, OpenClawId = "recent" }],
            });
            await provider.RetryHistoryAsync("main");
            var reloaded = await provider.LoadAsync();
            Assert.DoesNotContain("main", reloaded.FailedHistoryThreads!);
            Assert.Contains("main", reloaded.OlderHistoryThreads!);
            Assert.True(reloaded.HistoryRevisions!["main"] > after.HistoryRevisions!["main"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderHistory_ReunitesInvocationAndResultSplitAcrossPages(bool activeRun)
    {
        using var data = new OpenClaw.TestSupport.TempDirectory();
        var (bridge, provider, _, _) = CreateProvider([MainSession()],
            toolMetaCachePath: data.Combine("tool-metadata.json"),
            attachmentMetaCachePath: data.Combine("attachment-metadata.json"),
            lastChatStatePath: data.Combine("last-state.json"));
        await using (provider)
        {
            var history = RecoveryHistory(true, "Saved result preview");
            var invocation = history.Messages[0];
            var result = history.Messages[1];
            invocation.Ts = 1000;
            result.Ts = 2000;
            bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main", SessionId = "session", OlderCursor = "older",
                Messages = [result],
            });
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main");
            if (activeRun)
            {
                bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
                bridge.RaiseAgent(MakeAgentEvent("tool",
                    """{"phase":"start","toolCallId":"call","name":"read_file","args":{"path":"live.txt"}}""",
                    runId: "new-run"));
            }
            var before = await provider.LoadAsync();
            var existing = Assert.Single(before.Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.ToolCall && entry.ToolRunId == "r");
            bridge.OlderHistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main", SessionId = "session", Messages = [invocation],
            });
            await provider.LoadOlderHistoryAsync("main");
            var after = await provider.LoadAsync();
            Assert.Equal(activeRun ? 2 : 1,
                after.Timelines["main"].Entries.Count(entry => entry.Kind == ChatTimelineItemKind.ToolCall));
            var tool = Assert.Single(after.Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.ToolCall && entry.ToolRunId == "r");
            Assert.Equal(existing.Id, tool.Id);
            Assert.Equal(ChatToolCallStatus.Success, tool.ToolResult);
            Assert.Equal("Saved result preview", tool.ToolOutput);
            Assert.Equal("file.txt", tool.ToolArgs!["path"]!.GetValue<string>());
            Assert.Equal(existing.ToolResultReference, tool.ToolResultReference);
            Assert.Equal(before.Timelines["main"].TurnActive, after.Timelines["main"].TurnActive);
            Assert.Equal(before.Timelines["main"].ActiveToolCalls, after.Timelines["main"].ActiveToolCalls);
            if (activeRun)
                Assert.Equal(
                    before.Timelines["main"].Entries.Single(entry => entry.ToolRunId == "new-run"),
                    after.Timelines["main"].Entries.Single(entry => entry.ToolRunId == "new-run"));
            Assert.Equal(before.HistoryRevisions!["main"], after.HistoryRevisions!["main"]);
        }
    }

    [Fact]
    public async Task SendMessageAsync_WhenIdle_RendersTranscriptEntryBeforeAwaitingGateway()
    {
        var tcs = new TaskCompletionSource();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => tcs.Task;
        await provider.LoadAsync();
        snapshots.Clear();

        var sendTask = provider.SendMessageAsync("main", "Hello");

        // Snapshot must be emitted before SendChatMessageAsync completes.
        Assert.Single(snapshots);
        var timeline = snapshots[0].Timelines["main"];
        Assert.True(timeline.TurnActive);
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatTimelineItemKind.User, entry.Kind);
        Assert.Equal("Hello", entry.Text);
        Assert.Empty(GetQueuedMessages(snapshots[0], "main"));
        Assert.Single(bridge.SentMessages);
        Assert.Equal("Hello", bridge.SentMessages[0]);
        Assert.Equal("main", bridge.SentSessionKeys[0]);

        tcs.SetResult();
        await sendTask;
    }

    [Fact]
    public async Task SendMessageAsync_WhenIdle_DoesNotRenderQueueCardBeforeLifecycleStart()
    {
        var tcs = new TaskCompletionSource();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => tcs.Task;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        await provider.LoadAsync();
        snapshots.Clear();

        var sendTask = provider.SendMessageAsync("main", "Hello queue");

        Assert.Empty(GetQueuedMessages(snapshots[0], "main"));
        var pending = Assert.Single(snapshots[0].Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.User, pending.Kind);
        Assert.Equal("Hello queue", pending.Text);

        tcs.SetResult();
        await sendTask;

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "Hello queue");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.User, entry.Kind);
        Assert.Equal("Hello queue", entry.Text);
        AssertNoQueuedTranscriptDuplicate(snapshots, "main", "Hello queue");
    }

    [Fact]
    public async Task SendMessageAsync_AckDoesNotQueueStaleSnapshotThatCanResurrectClearedQueuedMessage()
    {
        var bridge = new FakeBridge { Sessions = new[] { MainSession() } };
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        var posted = new List<Action>();
        var provider = new OpenClawChatDataProvider(bridge, post: posted.Add);
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, e) => snapshots.Add(e.Snapshot);
        await provider.LoadAsync();
        posted.Clear();

        await provider.SendMessageAsync("main", "queued prompt");
        Assert.Single(posted);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        Assert.Single(posted);

        foreach (var action in posted)
            action();

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "queued prompt");
    }

    [Fact]
    public async Task SendMessageAsync_DuringActiveTurn_QueuesFollowUpsLocallyUntilTurnEnds()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");

        Assert.Equal(new[] { "first" }, bridge.SentMessages);
        Assert.Collection(
            GetQueuedMessages(snapshots[^1], "main"),
            queued =>
            {
                Assert.Equal("second", queued.Text);
                Assert.Equal(ChatQueuedMessageSendState.Queued, queued.SendState);
            });
        Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final"
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);
        Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
    }

    [Fact]
    public async Task AgentEvent_DuplicateTerminalForCompletedRun_DoesNotDispatchAdditionalQueuedMessage()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "b");
        await provider.SendMessageAsync("main", "c");

        Assert.Equal(new[] { "a" }, bridge.SentMessages);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);
        Assert.Equal(new[] { "a", "b" }, bridge.SentMessages);

        bridge.RaiseAgent(MakeAgentEvent("job", """{"state":"done"}""", runId: "run-1"));
        await Task.Delay(150);

        Assert.Equal(new[] { "a", "b" }, bridge.SentMessages);
        Assert.Collection(
            GetQueuedMessages(snapshots[^1], "main"),
            queued =>
            {
                Assert.Equal("c", queued.Text);
                Assert.Equal(ChatQueuedMessageSendState.Queued, queued.SendState);
            });
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "b");
    }

    [Fact]
    public async Task LifecycleStart_DoesNotClearNextQueuedMessageWhenEarlierEchoAlreadyClearedItsCard()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "first queued");
        await provider.SendMessageAsync("main", "second queued");
        Assert.Equal(new[] { "first queued" }, bridge.SentMessages);

        var queuedBeforeEcho = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal("second queued", queuedBeforeEcho.Text);
        Assert.Equal(ChatQueuedMessageSendState.Queued, queuedBeforeEcho.SendState);
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "first queued");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "first queued",
            State = "final"
        });

        var queuedAfterEcho = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal("second queued", queuedAfterEcho.Text);
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "first queued");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));

        var queuedAfterFirstStart = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal("second queued", queuedAfterFirstStart.Text);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final"
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);
        Assert.Equal(new[] { "first queued", "second queued" }, bridge.SentMessages);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second queued");
        AssertNoQueuedTranscriptDuplicate(snapshots, "main", "first queued");
        AssertNoQueuedTranscriptDuplicate(snapshots, "main", "second queued");
    }

    [Fact]
    public async Task AssistantFrames_DuringActiveLocalRun_DoNotPromoteLaterQueuedMessages()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.SendMessageAsync("main", "a");
        await provider.SendMessageAsync("main", "b");
        await provider.SendMessageAsync("main", "c");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Sounds good — send them through.",
            State = "final"
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Sounds good — send them through.",
            State = "final"
        });

        var latest = snapshots[^1];
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "a");
        Assert.DoesNotContain(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text is "b" or "c");
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "Sounds good — send them through.");
        Assert.Collection(
            GetQueuedMessages(latest, "main"),
            queued => Assert.Equal("b", queued.Text),
            queued => Assert.Equal("c", queued.Text));
    }

    [Fact]
    public async Task ChatSendAck_ForAlreadyActiveRun_DoesNotPromoteLaterQueuedMessages()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        await provider.SendMessageAsync("main", "r");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-active"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "r");

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        await provider.SendMessageAsync("main", "s");
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        await provider.SendMessageAsync("main", "t");

        var latest = snapshots[^1];
        Assert.DoesNotContain(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text is "s" or "t");
        Assert.Collection(
            GetQueuedMessages(latest, "main"),
            queued => Assert.Equal("s", queued.Text),
            queued => Assert.Equal("t", queued.Text));
    }

    [Fact]
    public async Task LifecycleEnd_KeepsLocalInitiatedStateWhenQueuedMessagesRemain()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "first");
        await provider.SendMessageAsync("main", "second");
        Assert.Equal(new[] { "first" }, bridge.SentMessages);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first run response",
            State = "final"
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first run response",
            State = "final"
        });

        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);
        Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "first run response");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));

        var latest = snapshots[^1];
        Assert.Empty(GetQueuedMessages(latest, "main"));
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "first");
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
    }

    [Fact]
    public async Task SendMessageAsync_GatewayThrows_AppendsErrorAndRethrows()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => throw new InvalidOperationException("boom");
        await provider.LoadAsync();
        snapshots.Clear();
        notifications.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.SendMessageAsync("main", "Hi"));

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User && e.Text == "Hi");
        Assert.Contains(timeline.Entries, e => e.Kind == ChatTimelineItemKind.Status && e.Text.Contains("boom"));
        Assert.False(timeline.TurnActive);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Contains(notifications, n => n.Kind == ChatProviderNotificationKind.Error);
    }

    [Fact]
    public async Task SendMessageAsync_TerminalAckStatus_AppendsErrorAndKeepsFailedQueuedMessage()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "failed", Error = "model unavailable" });
        await provider.LoadAsync();
        snapshots.Clear();
        notifications.Clear();

        await Assert.ThrowsAsync<ChatSendRejectedException>(() =>
            provider.SendMessageAsync("main", "Hi"));

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User && e.Text == "Hi");
        Assert.Contains(timeline.Entries, e => e.Kind == ChatTimelineItemKind.Status && e.Text.Contains("model unavailable"));
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Contains(notifications, n => n.Kind == ChatProviderNotificationKind.Error);
    }

    [Fact]
    public async Task SendMessageAsync_FailedFirstSendDoesNotOrphanLaterQueuedSend()
    {
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) =>
        {
            sendCount++;
            return sendCount == 1 ? firstGate.Task : secondGate.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "failed", Error = "first failed" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-b", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var firstSend = provider.SendMessageAsync("main", "a");
        var secondSend = provider.SendMessageAsync("main", "b");
        firstGate.SetResult();
        await Assert.ThrowsAsync<ChatSendRejectedException>(() => firstSend);

        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);
        secondGate.SetResult();
        await secondSend;
        for (var i = 0; i < 20 && bridge.SendResults.Count > 0; i++)
            await Task.Delay(10);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-b"));

        var latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "a");
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "b");
        Assert.Empty(GetQueuedMessages(latest, "main"));
    }

    [Fact]
    public async Task LifecycleEnd_IgnoresFailedQueuedMessagesWhenClearingLocalInitiatedState()
    {
        var historyCalls = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-a", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "failed", Error = "second failed" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        await provider.SendMessageAsync("main", "b");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-a"));

        for (var i = 0; i < 20; i++)
        {
            if (GetQueuedMessages(snapshots[^1], "main").Any(q =>
                q.Text == "b" &&
                q.SendState == ChatQueuedMessageSendState.Failed))
            {
                break;
            }
            await Task.Delay(10);
        }
        var failed = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal("b", failed.Text);
        Assert.Equal(ChatQueuedMessageSendState.Failed, failed.SendState);

        bridge.HistoryBehavior = _ =>
        {
            historyCalls++;
            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = new[]
                {
                    new ChatMessageInfo
                    {
                        SessionKey = "main",
                        Role = "user",
                        Text = "remote after failed card",
                        Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        OpenClawSeq = 30
                    }
                }
            });
        };
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run"));

        for (var i = 0; i < 20 && historyCalls == 0; i++)
            await Task.Delay(10);

        Assert.True(historyCalls > 0);
    }

    [Fact]
    public async Task LifecycleEnd_IgnoresFailedQueuedMessagesAfterLaterAcceptedSend()
    {
        var historyCalls = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-a", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "failed", Error = "second failed" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-next", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        await provider.SendMessageAsync("main", "failed card");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-a"));
        for (var i = 0; i < 20; i++)
        {
            if (GetQueuedMessages(snapshots[^1], "main").Any(q => q.SendState == ChatQueuedMessageSendState.Failed))
                break;
            await Task.Delay(10);
        }

        await provider.SendMessageAsync("main", "next local");
        Assert.Contains(GetQueuedMessages(snapshots[^1], "main"), q =>
            q.Text == "failed card" &&
            q.SendState == ChatQueuedMessageSendState.Failed);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "next local");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-next"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-next"));
        bridge.HistoryBehavior = _ =>
        {
            historyCalls++;
            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = new[]
                {
                    new ChatMessageInfo
                    {
                        SessionKey = "main",
                        Role = "user",
                        Text = "remote after completed local",
                        Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        OpenClawSeq = 31
                    }
                }
            });
        };
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run"));

        for (var i = 0; i < 20 && historyCalls == 0; i++)
            await Task.Delay(10);

        Assert.True(historyCalls > 0);
    }

    [Fact]
    public async Task Status_ReconnectKeepsUnsentQueuedMessagesAsFailed()
    {
        var sendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();

        var sendTask = provider.SendMessageAsync("main", "active across reconnect");
        await provider.SendMessageAsync("main", "pending across reconnect");
        Assert.Equal("pending across reconnect", Assert.Single(GetQueuedMessages(snapshots[^1], "main")).Text);

        bridge.RaiseStatus(ConnectionStatus.Connected);

        var queued = GetQueuedMessages(snapshots[^1], "main");
        var pending = Assert.Single(queued, message => message.Text == "pending across reconnect");
        Assert.Equal(ChatQueuedMessageSendState.Failed, pending.SendState);
        Assert.Equal(
            "The connection dropped before the gateway accepted this message.",
            pending.ErrorText);
        Assert.Equal(["active across reconnect"], bridge.SentMessages);

        sendGate.SetResult();
        await sendTask;

        queued = GetQueuedMessages(snapshots[^1], "main");
        pending = Assert.Single(queued, message => message.Text == "pending across reconnect");
        Assert.Equal(ChatQueuedMessageSendState.Failed, pending.SendState);
        Assert.Equal(["active across reconnect"], bridge.SentMessages);
        Assert.DoesNotContain(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == "pending across reconnect");

        bridge.RaiseSessions([MainSession()]);
        await Task.Delay(ChatSendQueuePolicy.DrainDelay + TimeSpan.FromMilliseconds(100));

        Assert.Equal(["active across reconnect"], bridge.SentMessages);
        Assert.Contains(
            GetQueuedMessages(snapshots[^1], "main"),
            message => message.Text == "pending across reconnect" &&
                       message.SendState == ChatQueuedMessageSendState.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLostDuringActiveSend_RetainsUncertainMessageAndQueuedMessageAsNotAccepted(
        bool statusBeforeCancellation)
    {
        // The client cancels a dispatched chat.send when its connection drops and then reports the
        // disconnect, but the provider can observe the two in either order. The active message may
        // have reached the gateway, so its cancellation is not a send failure, and the queued
        // message must not be dispatched into the dropped connection.
        var sendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var activeSend = provider.SendMessageAsync("main", "active across drop");
        await provider.SendMessageAsync("main", "queued across drop");
        if (statusBeforeCancellation)
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
        sendGate.SetException(new OperationCanceledException("Request canceled"));
        await activeSend;
        if (!statusBeforeCancellation)
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        Assert.DoesNotContain(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Text.Contains("Request canceled", StringComparison.Ordinal));
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var queued = GetQueuedMessages(snapshots[^1], "main");
        var notSent = Assert.Single(queued, message => message.Text == "queued across drop");
        Assert.Equal(ChatQueuedMessageSendState.Failed, notSent.SendState);
        Assert.Equal(
            "The connection dropped before the gateway accepted this message.",
            notSent.ErrorText);
        Assert.Contains(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.Status &&
                     entry.Text.Contains(
                         "Chat_Notification_ConnectionInterrupted",
                         StringComparison.Ordinal));
        Assert.Equal(["active across drop"], bridge.SentMessages);
        Assert.DoesNotContain(notifications, n => n.Kind == ChatProviderNotificationKind.Error);
    }

    [Fact]
    public async Task Status_ReconnectAfterActiveRun_DoesNotStrandFutureSendBehindStaleRunId()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-a", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-b", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        Assert.Equal(new[] { "a" }, bridge.SentMessages);

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "b");

        Assert.Equal(new[] { "a", "b" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Contains(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "b");
    }

    [Fact]
    public async Task SendMessageAsync_RejectsEmptyMessage()
    {
        var (_, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => provider.SendMessageAsync("main", "  "));
    }

    [Fact]
    public async Task ChatMessageReceived_FinalAssistant_AppendsAssistantEntry()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();
        notifications.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Hello from assistant",
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "Hello from assistant");
        Assert.False(timeline.TurnActive);
        Assert.Contains(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Fact]
    public async Task ChatMessageReceived_AssistantNoReply_IsSuppressed()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();
        notifications.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "no_reply",
            State = "final"
        });

        var timeline = (await provider.LoadAsync()).Timelines["main"];
        Assert.Empty(snapshots);
        Assert.Empty(timeline.Entries);
        Assert.DoesNotContain(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Fact]
    public async Task ChatMessageReceived_DeltaAssistant_AppendsAssistantWithoutEndingTurn()
    {
        // Block-streamed deltas carry cumulative assistant text and should
        // upsert the active assistant entry without ending the turn.
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();
        notifications.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Hello",
            State = "delta"
        });

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "Hello");
        Assert.True(timeline.TurnActive);
        Assert.DoesNotContain(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatMessageReceived_CancelledRunLateFinal_CannotEndANewerActiveRun(
        bool terminalCleanupBeforeNewRun)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        bridge.IsConnected = true;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "old-run", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run", Status = "started" });
        await provider.LoadAsync();
        await provider.SendMessageAsync("main", "First question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        bridge.RaiseChat(AssistantDelta("Old partial", "old-run"));
        await provider.StopResponseAsync("main");
        Assert.Contains("old-run", bridge.AbortedRunIds);
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);

        if (terminalCleanupBeforeNewRun)
        {
            bridge.RaiseChat(AssistantDelta("STALE idle delta", "old-run"));
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "old-run", Role = "assistant",
                Text = "STALE idle final", State = "final",
            });
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, e => e.Text.Contains("STALE", StringComparison.Ordinal));
        }

        await provider.SendMessageAsync("main", "Second question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        bridge.RaiseChat(AssistantDelta("New partial", "new-run"));
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        notifications.Clear();

        var beforeLateEvents = snapshots[^1].Timelines["main"];
        bridge.RaiseChat(AssistantDelta("STALE delta", "old-run"));
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries,
            e => e.Text.Contains("STALE", StringComparison.Ordinal));
        Assert.Equal(beforeLateEvents, snapshots[^1].Timelines["main"]);
        var beforeLateFinal = snapshots[^1].Timelines["main"];
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "old-run", Role = "assistant",
            Text = "STALE final", State = "final",
        });

        Assert.True(snapshots[^1].Timelines["main"].TurnActive,
            "A cancelled run's late final ended the new turn.");
        Assert.Equal(beforeLateFinal, snapshots[^1].Timelines["main"]);
        Assert.DoesNotContain(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));
        Assert.Equal(beforeLateFinal, snapshots[^1].Timelines["main"]);

        bridge.RaiseChat(AssistantDelta("New partial Still active after old events.", "new-run"));
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries,
            e => e.Text == "New partial Still active after old events.");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "new-run", Role = "assistant",
            Text = "New final", State = "final",
        });
        var completed = snapshots[^1].Timelines["main"];
        Assert.False(completed.TurnActive);
        Assert.Contains(completed.Entries, e => e.Kind == ChatTimelineItemKind.Assistant && e.Text == "New final");
        Assert.DoesNotContain(completed.Entries, e => e.Text.Contains("STALE", StringComparison.Ordinal));
        Assert.Single(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatMessageReceived_FinalAfterLifecycleEnd_OnlyCompletesNonAbortedRun(bool aborted)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "run", Role = "assistant",
            Text = "Partial", State = "delta",
        });
        if (aborted)
            await provider.StopResponseAsync("main");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run"));
        notifications.Clear();
        var beforeFinal = snapshots[^1].Timelines["main"];
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "run", Role = "assistant",
            Text = "Complete answer", State = "final",
        });
        var afterFinal = snapshots[^1].Timelines["main"];
        Assert.False(afterFinal.TurnActive);
        if (aborted)
        {
            Assert.Equal(beforeFinal, afterFinal);
            Assert.Empty(notifications);
        }
        else
        {
            Assert.Contains(afterFinal.Entries, e => e.Text == "Complete answer");
            Assert.Single(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
        }
    }

    [Fact]
    public async Task ChatMessageReceived_RunCorrelation_PreservesOtherSessionsAndRemoteFinal()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[]
        {
            MainSession(), new SessionInfo { Key = "other", DisplayName = "Other" },
        });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "main-run"));
        var main = snapshots[^1].Timelines["main"];
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "other", RunId = "remote-run", Role = "assistant",
            Text = "Remote final without lifecycle", State = "final",
        });
        Assert.Equal(main, snapshots[^1].Timelines["main"]);
        Assert.False(snapshots[^1].Timelines["other"].TurnActive);
        Assert.Contains(snapshots[^1].Timelines["other"].Entries, e => e.Text == "Remote final without lifecycle");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "Legacy final", State = "final",
        });
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
    }

    [Theory]
    [InlineData("chat", false)]
    [InlineData("chat", true)]
    [InlineData("session.message", false)]
    [InlineData("session.message", true)]
    public async Task ChatMessageReceived_RejectedWireFinalCannotEmitNotification(string eventName, bool legacy)
    {
        using var identity = new OpenClaw.TestSupport.TempDirectory();
        using var client = new OpenClawGatewayClient("ws://127.0.0.1:1", "test-token", identityPath: identity.Path);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        var notifications = new List<OpenClawNotification>();
        client.ChatMessageReceived += (_, message) => bridge.RaiseChat(message);
        client.NotificationReceived += (_, notification) => notifications.Add(notification);
        var processMessage = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        void Final(string runId, string text)
        {
            var payload = new Dictionary<string, object>
            {
                ["sessionKey"] = "main", ["runId"] = runId, ["state"] = "final",
            };
            if (legacy)
            {
                payload["role"] = "assistant";
                payload["text"] = text;
            }
            else
                payload["message"] = new { role = "assistant", content = text };
            processMessage.Invoke(client, [JsonSerializer.Serialize(new { type = "event", @event = eventName, payload })]);
        }

        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old"));
        await provider.StopResponseAsync("main");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new"));
        bridge.RaiseChat(AssistantDelta("Current partial", "new"));
        var current = snapshots[^1].Timelines["main"];
        Final("old", "Stale final");
        Assert.Equal(current, snapshots[^1].Timelines["main"]);
        Assert.Empty(notifications);
        Final("new", "Current complete answer");
        Assert.Equal("Current complete answer", Assert.Single(notifications).FullMessage);
    }

    [Fact]
    public async Task ChatMessageReceived_IdentifiedDuplicateFinalKeepsNotification()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        await provider.LoadAsync();
        ChatMessageInfo Final() => new()
        {
            SessionKey = "main", Role = "assistant", Text = "Same answer", State = "final",
            OpenClawId = "gateway-message-1", Ts = 1714600005000,
        };

        var first = Final();
        bridge.RaiseChat(first);
        var duplicate = Final();
        bridge.RaiseChat(duplicate);

        Assert.Single(snapshots[^1].Timelines["main"].Entries, entry => entry.Kind == ChatTimelineItemKind.Assistant);
        Assert.False(first.IsNotificationSuppressed);
        Assert.False(duplicate.IsNotificationSuppressed,
            "Duplicate-frame dedupe must not veto notifications; only cancelled-run admission does.");
    }

    [Fact]
    public async Task ChatMessageReceived_FinalAfterLifecycleEnd_DoesNotDuplicateAssistant()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "partial",
            State = "delta"
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final"
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final"
        });

        var timeline = (await provider.LoadAsync()).Timelines["main"];
        var assistant = Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal("final", assistant.Text);
        Assert.False(assistant.IsStreaming);
        Assert.False(timeline.TurnActive);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task CompletedRun_LateSnapshotCannotReactivateOrBlockQueue(
        bool hasRunId, bool receivesFinal, bool queuedBeforeEnd)
    {
        var drains = new Queue<Func<Task>>();
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()], queueDrainScheduler: work =>
            {
                drains.Enqueue(work);
                return Task.CompletedTask;
            });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "run-1", Role = "assistant",
            State = "delta", Text = "partial",
        });
        if (queuedBeforeEnd)
            await provider.SendMessageAsync("main", "second");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = hasRunId ? "run-1" : null,
            Role = "assistant", Text = "completed answer",
        });
        var reconciled = snapshots[^1].Timelines["main"];
        Assert.False(reconciled.TurnActive);
        Assert.Equal("completed answer",
            Assert.Single(reconciled.Entries, entry => entry.Kind == ChatTimelineItemKind.Assistant).Text);
        if (receivesFinal)
        {
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "run-1", Role = "assistant",
                State = "final", Text = "completed answer",
            });
        }
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Single(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant && !entry.IsBackgroundFinal);
        if (!queuedBeforeEnd)
            await provider.SendMessageAsync("main", "second");
        await provider.SendMessageAsync("main", "third");
        while (drains.TryDequeue(out var drain))
            await drain();
        Assert.Equal(["first", "second"], bridge.SentMessages);

        // A replayed old terminal must not release the next run's queued input.
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        while (drains.TryDequeue(out var drain))
            await drain();
        Assert.Equal(["first", "second"], bridge.SentMessages);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-2"));
        while (drains.TryDequeue(out var drain))
            await drain();
        Assert.Equal(["first", "second", "third"], bridge.SentMessages);
    }

    [Theory]
    [InlineData("assistant", """{"delta":"late output"}""")]
    [InlineData("reasoning", """{"delta":"late reasoning"}""")]
    [InlineData("lifecycle", """{"phase":"start"}""")]
    public async Task CompletedRun_LateAgentEventCannotReactivate(
        string stream, string data)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "run-1", Role = "assistant",
            State = "delta", Text = "answer",
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        var completed = snapshots[^1].Timelines["main"];

        bridge.RaiseAgent(MakeAgentEvent(stream, data, runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        Assert.Equal(completed, snapshots[^1].Timelines["main"]);
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        await provider.SendMessageAsync("main", "next");
        Assert.Equal(["next"], bridge.SentMessages);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CompletedRun_FirstAssistantSnapshotAfterEndCannotAdmitTurn(
        bool hasRunId, bool hasStatus)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        if (hasStatus)
        {
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "system", OpenClawKind = "compaction",
                Text = "Compacted",
            });
        }
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = hasRunId ? "run-1" : null,
            Role = "assistant", Text = "delayed answer",
        });

        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries, e => e.Text == "delayed answer");
        await provider.SendMessageAsync("main", "next");
        Assert.Equal(["next"], bridge.SentMessages);
    }

    [Fact]
    public async Task ChatMessageReceived_DeltaAfterFinalAssistant_DoesNotReactivateTurn()
    {
        var (bridge, provider, _, notifications) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final answer",
            State = "final"
        });
        notifications.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "late trailing frame",
            State = "delta"
        });

        var timeline = (await provider.LoadAsync()).Timelines["main"];
        var assistant = Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal("final answer", assistant.Text);
        Assert.False(assistant.IsStreaming);
        Assert.False(timeline.TurnActive);
        Assert.DoesNotContain(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TranscriptSnapshot_PreservesTurnAdmission(bool hasActiveTurn)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        if (hasActiveTurn)
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "persisted answer",
            IsTranscriptSnapshot = true,
        });

        Assert.Equal(hasActiveTurn, snapshots[^1].Timelines["main"].TurnActive);
        Assert.Equal("persisted answer", Assert.Single(snapshots[^1].Timelines["main"].Entries).Text);
        Assert.DoesNotContain(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Fact]
    public async Task AssistantFinal_CommitsBeforeSubscriberAdmitsNextTurn()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        var admittedNext = false;
        provider.Changed += (_, change) =>
        {
            if (admittedNext || !change.Snapshot.Timelines["main"].Entries.Any(
                    entry => entry.Text == "first complete" && !entry.IsStreaming))
                return;
            admittedNext = true;
            provider.SendMessageAsync("main", "second").GetAwaiter().GetResult();
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
        };

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "run-1", Role = "assistant",
            State = "final", Text = "first complete",
        });

        Assert.True(admittedNext);
        Assert.Equal(["second"], bridge.SentMessages);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Equal("run-2", snapshots[^1].Timelines["main"].RunUsage!.RunId);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public async Task CompletedRun_RichTranscriptReconcilesWithoutReopeningTurn(
        bool isFinal, bool hasRunId, bool hasCallId)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        var completed = snapshots[^1].Timelines["main"];

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = hasRunId ? "run-1" : null, Role = "assistant", Text = "completed answer",
            State = isFinal ? "final" : null, IsTranscriptSnapshot = true,
            Presentation = new(RunId: hasRunId ? "run-1" : null, MessageId: "answer-1"),
            ContentParts =
            [
                new() { Kind = ChatMessageContentPartKind.Tool, Tool = new()
                    { Kind = ChatToolContentKind.Call, CallId = hasCallId ? "read-1" : null, ToolName = "read" } },
                new() { Kind = ChatMessageContentPartKind.Tool, Tool = new()
                    { Kind = ChatToolContentKind.Result, CallId = hasCallId ? "read-1" : null, ToolName = "read", Text = "ready" } },
                new() { Kind = ChatMessageContentPartKind.Text, Text = "completed answer",
                    Phase = "final_answer", TextSignatureId = "answer-block" },
                new() { Kind = ChatMessageContentPartKind.Reasoning, Text = "recorded reasoning",
                    TextSignatureId = "reasoning-block" },
            ],
        });

        var actual = snapshots[^1].Timelines["main"];
        Assert.False(actual.TurnActive);
        Assert.Equal(completed.TurnStartedAt, actual.TurnStartedAt);
        Assert.Equal(completed.TurnEndedAt, actual.TurnEndedAt);
        Assert.Empty(actual.ActiveToolCalls);
        var tool = Assert.Single(actual.Entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal(ChatToolCallStatus.Success, tool.ToolResult);
        Assert.Equal("ready", tool.ToolOutput);
        Assert.Equal("completed answer",
            Assert.Single(actual.Entries, entry => entry.Kind == ChatTimelineItemKind.Assistant).Text);
    }

    [Theory]
    [InlineData("approved", false)]
    [InlineData("denied", false)]
    [InlineData("approved", true)]
    [InlineData("denied", true)]
    public async Task CompletedRun_ToolReviewOutcomeRefinesRetainedIdleRow(string outcome, bool newerTurn)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"read","toolCallId":"read-1"}""", runId: "run-1"));
        var review = MakeAgentEvent("tool",
            """{"phase":"review","name":"read","toolCallId":"read-1","review":{"id":"review-1","label":"Review","status":"in_progress"}}""",
            runId: "run-1");
        review.Seq = 2;
        bridge.RaiseAgent(review);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        if (newerTurn)
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
        review = MakeAgentEvent("tool", $$$"""
            {"phase":"review","name":"read","toolCallId":"read-1","review":{"id":"review-1","label":"Review","status":"{{{outcome}}}"}}
            """, runId: "run-1");
        review.Seq = 3;
        bridge.RaiseAgent(review);

        var actual = snapshots[^1].Timelines["main"];
        Assert.Equal(newerTurn, actual.TurnActive);
        Assert.Equal(newerTurn ? "in_progress" : outcome,
            Assert.Single(Assert.Single(actual.Entries,
                entry => entry.Kind == ChatTimelineItemKind.ToolCall).ToolReviews!).Status);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, false, true)]
    public async Task AssistantFinal_BeforeQueuedSendAcknowledgmentDoesNotReopenTurn(
        bool transcriptSnapshot, bool lifecycleStarted, bool queuedFollowup, bool agentStream)
    {
        var drains = new Queue<Func<Task>>();
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()], queueDrainScheduler: work =>
            {
                drains.Enqueue(work);
                return Task.CompletedTask;
            });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.SendBehavior = (text, _, _) =>
        {
            if (text != "second")
                return Task.CompletedTask;
            sending.TrySetResult();
            return acknowledge.Task;
        };
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        var drain = drains.Dequeue()();
        try
        {
            await sending.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (lifecycleStarted)
                bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
            if (agentStream)
            {
                bridge.RaiseChat(AssistantDelta("Working...", "run-2"));
                bridge.RaiseAgent(MakeAgentEvent("tool",
                    """{"phase":"start","toolCallId":"call","name":"read_file","args":{"path":"fixture.txt"}}""",
                    runId: "run-2"));
            }
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "run-2", Role = "assistant",
                State = "final", Text = "second answer", IsTranscriptSnapshot = transcriptSnapshot,
            });
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            if (queuedFollowup)
            {
                await provider.SendMessageAsync("main", "third");
                Assert.Equal(lifecycleStarted ? ["first", "second"] : ["first", "second", "third"],
                    bridge.SentMessages);
            }
            acknowledge.TrySetResult();
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-2"));
            while (drains.TryDequeue(out var remaining))
                await remaining();

            var completed = snapshots[^1].Timelines["main"];
            Assert.Equal(queuedFollowup, completed.TurnActive);
            Assert.Equal(agentStream ? ["first", "second", "Working...", "second answer"] :
                    queuedFollowup ? ["first", "second", "second answer", "third"] :
                    ["first", "second", "second answer"],
                completed.Entries.Where(entry => entry.Kind != ChatTimelineItemKind.ToolCall).Select(entry => entry.Text));
            if (agentStream)
            {
                Assert.Equal([ChatTimelineItemKind.User, ChatTimelineItemKind.User,
                    ChatTimelineItemKind.Assistant, ChatTimelineItemKind.ToolCall, ChatTimelineItemKind.Assistant],
                    completed.Entries.Select(entry => entry.Kind));
                Assert.Equal("read_file", Assert.Single(completed.Entries,
                    entry => entry.Kind == ChatTimelineItemKind.ToolCall).ToolName);
            }
            if (!queuedFollowup)
                await provider.SendMessageAsync("main", "third");
            Assert.Equal(["first", "second", "third"], bridge.SentMessages);
        }
        finally
        {
            acknowledge.TrySetResult();
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData("run-2", true)]
    [InlineData("unrelated", false)]
    public async Task LateQueuedAcknowledgement_OnlyReconcilesItsCompletedRun(
        string completedRunId, bool newerRun)
    {
        var drains = new Queue<Func<Task>>();
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()], queueDrainScheduler: work =>
            {
                drains.Enqueue(work);
                return Task.CompletedTask;
            });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.SendBehavior = (_, _, _) =>
        {
            sending.TrySetResult();
            return acknowledge.Task;
        };
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        var drain = drains.Dequeue()();
        try
        {
            await sending.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: completedRunId));
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = completedRunId, Role = "assistant",
                State = "final", Text = "completed answer",
            });
            if (newerRun)
            {
                bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "newer"));
                bridge.RaiseChat(new ChatMessageInfo
                {
                    SessionKey = "main", RunId = "newer", Role = "assistant",
                    State = "delta", Text = "newer response",
                });
            }
            acknowledge.TrySetResult();
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
            while (drains.TryDequeue(out var remaining))
                await remaining();

            var actual = snapshots[^1].Timelines["main"];
            Assert.True(actual.TurnActive);
            Assert.Equal(newerRun
                    ? ["first", "second", "completed answer", "newer response"]
                    : ["first", "completed answer", "second"],
                actual.Entries.Select(entry => entry.Text));
            if (newerRun)
                Assert.True(Assert.Single(actual.Entries, entry => entry.Text == "newer response").IsStreaming);
            Assert.Equal(["first", "second"], bridge.SentMessages);
        }
        finally
        {
            acknowledge.TrySetResult();
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ChatMessageReceived_DeltaAfterFinalAssistantBeforeLifecycleEnd_DoesNotReactivateTurn()
    {
        var (bridge, provider, _, notifications) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final answer",
            State = "final"
        });
        notifications.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "late trailing frame",
            State = "delta"
        });

        var timeline = (await provider.LoadAsync()).Timelines["main"];
        var assistant = Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal("final answer", assistant.Text);
        Assert.False(assistant.IsStreaming);
        Assert.False(timeline.TurnActive);
        Assert.DoesNotContain(notifications, n => n.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Fact]
    public async Task ChatMessageReceived_UserEcho_AttachesGatewayIdentityToExactLocalRow()
    {
        // After sending a message locally, the SSE echo of that same text
        // should be suppressed as a gateway echo while atomically moving the
        // queued card into the transcript.
        var tcs = new TaskCompletionSource();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => tcs.Task;
        await provider.LoadAsync();

        _ = provider.SendMessageAsync("main", "hi");
        snapshots.Clear(); // clear the snapshot from SendMessageAsync

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "hi",
            State = "final",
            OpenClawId = "gateway-hi",
            OpenClawSeq = 7,
        });

        var timeline = Assert.Single(snapshots).Timelines["main"];
        Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User && e.Text == "hi");
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        var user = Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User);
        var meta = provider.GetEntryMetadata("main")[user.Id];
        Assert.Equal("gateway-hi", meta.GatewayMessageId);
        Assert.Equal(7, meta.OpenClawSeq);
        Assert.False(meta.IsLocalQueuedSend);
        Assert.NotNull(meta.LocalQueuedMessageId);

        tcs.SetResult();
    }

    [Fact]
    public async Task ChatMessageReceived_UserEcho_ReconcilesExistingQueuedPromotionAfterPendingEchoExpires()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-d", Status = "started" });
        await provider.SendMessageAsync("main", "d");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-d"));

        var promoted = Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "d");
        var beforeMeta = provider.GetEntryMetadata("main");
        Assert.True(beforeMeta[promoted.Id].IsLocalQueuedSend);
        Assert.Null(beforeMeta[promoted.Id].OpenClawSeq);
        snapshots.Clear();

        // A non-identified local echo can consume the pending echo queue after
        // lifecycle.start has already promoted the queued bubble. The later
        // gateway-confirmed row still needs to reconcile onto that bubble.
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "d",
            State = "final"
        });
        Assert.Empty(snapshots);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "d",
            State = "final",
            Ts = DateTimeOffset.UtcNow.AddSeconds(-7).ToUnixTimeMilliseconds(),
            OpenClawId = "f3ed25d3",
            OpenClawSeq = 9
        });

        var timeline = snapshots[^1].Timelines["main"];
        var user = Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User && e.Text == "d");
        var afterMeta = provider.GetEntryMetadata("main");
        Assert.Equal("f3ed25d3", afterMeta[user.Id].GatewayMessageId);
        Assert.Equal(9, afterMeta[user.Id].OpenClawSeq);
        Assert.False(afterMeta[user.Id].IsLocalQueuedSend);
    }

    [Fact]
    public async Task ChatMessageReceived_UserEcho_DoesNotReconcileStaleIdenticalConfirmedRemoteMessage()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-same", Status = "started" });
        await provider.SendMessageAsync("main", "same");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-same"));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "same",
            State = "final"
        });
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "same",
            State = "final",
            Ts = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
            OpenClawId = "remote-later",
            OpenClawSeq = 50
        });

        var users = snapshots[^1].Timelines["main"].Entries
            .Where(e => e.Kind == ChatTimelineItemKind.User && e.Text == "same")
            .ToArray();
        Assert.Equal(2, users.Length);

        var afterMeta = provider.GetEntryMetadata("main");
        Assert.Contains(users, user =>
            afterMeta[user.Id].IsLocalQueuedSend &&
            afterMeta[user.Id].OpenClawSeq is null);
        Assert.Contains(users, user =>
            afterMeta[user.Id].GatewayMessageId == "remote-later" &&
            afterMeta[user.Id].OpenClawSeq == 50 &&
            !afterMeta[user.Id].IsLocalQueuedSend);
    }

    [Fact]
    public async Task ChatMessageReceived_NoEnvelopeEchoDoesNotChooseBetweenPlainAndMediaPromotions()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-media", Status = "started" });
        await provider.SendMessageAsync("main", "same", default,
        [
            new ChatAttachment
            {
               Type = "image",
               MimeType = "image/png",
               FileName = "same.png",
               Content = Convert.ToBase64String([1]),
            },
        ]);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-media"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-media"));

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-plain", Status = "started" });
        await provider.SendMessageAsync("main", "same");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-plain"));
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "same",
            State = "final",
            OpenClawId = "remote-same",
            OpenClawSeq = 99,
        });

        var users = snapshots[^1].Timelines["main"].Entries
            .Where(entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "same")
            .ToArray();
        Assert.Equal(3, users.Length);
        var metadata = provider.GetEntryMetadata("main");
        Assert.Equal(2, users.Count(user => metadata[user.Id].IsLocalQueuedSend));
        Assert.Single(users, user => metadata[user.Id].GatewayMessageId == "remote-same");
    }

    [Fact]
    public async Task ChatMessageReceived_NoEnvelopeEchoDoesNotConsumeSingleMediaPromotion()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-media", Status = "started" });
        await provider.SendMessageAsync("main", "same", default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "same.png",
                Content = Convert.ToBase64String([1]),
            },
        ]);
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "same",
            State = "final",
            OpenClawId = "remote-same",
            OpenClawSeq = 99,
        });

        var users = snapshots[^1].Timelines["main"].Entries
            .Where(entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "same")
            .ToArray();
        Assert.Equal(2, users.Length);
        var metadata = provider.GetEntryMetadata("main");
        Assert.Contains(users, user => metadata[user.Id].IsLocalQueuedSend);
        Assert.Contains(users, user => metadata[user.Id].GatewayMessageId == "remote-same");
    }

    [Fact]
    public async Task SendMessageAsync_WhenGatewayThrows_DoesNotSuppressFutureRemoteUserEcho()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => throw new InvalidOperationException("gateway down");
        await provider.LoadAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.SendMessageAsync("main", "same text"));

        bridge.SendBehavior = null;
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "same text",
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Equal(2, timeline.Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "same text"));
    }

    [Fact]
    public async Task AgentEvent_ToolStart_AppendsToolCallEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"powershell","args":{"command":"ls"}}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatTimelineItemKind.ToolCall, entry.Kind);
        Assert.Equal("PowerShell", entry.ToolName);
        Assert.Equal("ls", entry.Text);
        Assert.Equal(ChatToolCallStatus.InProgress, entry.ToolResult);
        Assert.Equal("ls", entry.ToolArgs?["command"]?.GetValue<string>());
    }

    [Fact]
    public async Task AgentEvent_ToolStartThenResult_MarksToolSuccess()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"grep","args":{"pattern":"foo"}}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"grep","args":{"pattern":"foo"}}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
    }

    [Fact]
    public async Task AgentEvent_JobError_EmitsErrorEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.SendMessageAsync("main", "prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        snapshots.Clear();

        var evt = MakeAgentEvent("job", """{"state":"error"}""", runId: "run");
        evt.Summary = "kaboom";
        bridge.RaiseAgent(evt);

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status && e.Text.Contains("kaboom"));
    }

    [Fact]
    public async Task AgentEvent_JobError_DispatchesNextQueuedMessage()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");

        var evt = MakeAgentEvent("job", """{"state":"error"}""", runId: "run-1");
        evt.Summary = "kaboom";
        bridge.RaiseAgent(evt);

        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() =>
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Count(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "second") == 1);

        Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
    }

    [Fact]
    public async Task AgentEvent_JobDone_ClearsTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.SendMessageAsync("main", "hi");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));

        bridge.RaiseAgent(MakeAgentEvent("job", """{"state":"done"}""", runId: "run"));

        // Snapshot the timeline directly.
        var snap = await provider.LoadAsync();
        Assert.False(snap.Timelines["main"].TurnActive);
    }

    [Fact]
    public async Task SessionsUpdated_RebuildsThreadsAndSeedsTimelines()
    {
        var (bridge, provider, snapshots, _) = CreateProvider();
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseSessions(new[]
        {
            new SessionInfo { Key = "main", IsMain = true, DisplayName = "Main" },
            new SessionInfo { Key = "sub:abc", IsMain = false, DisplayName = "Sub" }
        });

        var snap = snapshots[^1];
        Assert.Equal(2, snap.Threads.Length);
        Assert.True(snap.Timelines.ContainsKey("main"));
        Assert.True(snap.Timelines.ContainsKey("sub:abc"));
        Assert.Equal("main", snap.DefaultThreadId);
    }

    [Fact]
    public async Task LoadHistoryAsync_OrdersMessagesByOpenClawSequenceBeforeTimestamp()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "c", Ts = 1_000, OpenClawSeq = 3 },
                new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "a", Ts = 3_000, OpenClawSeq = 1 },
                new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "b", Ts = 2_000, OpenClawSeq = 2 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var entries = snapshots[^1].Timelines["main"].Entries
            .Where(e => e.Kind == ChatTimelineItemKind.User)
            .Select(e => e.Text)
            .ToArray();
        Assert.Equal(new[] { "a", "b", "c" }, entries);
    }

    [Fact]
    public async Task LoadHistoryAsync_KeepsGatewayOrderWhenOnlySomeRowsHaveOpenClawSequence()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "r", Ts = 1_000 },
                new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "s", Ts = 2_000 },
                new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "t", Ts = 500, OpenClawSeq = 1 },
                new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "u", Ts = 600, OpenClawSeq = 2 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var entries = snapshots[^1].Timelines["main"].Entries
            .Where(e => e.Kind == ChatTimelineItemKind.User)
            .Select(e => e.Text)
            .ToArray();
        Assert.Equal(new[] { "r", "s", "t", "u" }, entries);
    }

    [Fact]
    public async Task LoadHistoryAsync_DedupesQueuedLocalPromotionsWhenHistoryTimestampDiffers()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-a", Status = "started" });
        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "a",
            State = "final",
            OpenClawId = "gateway-a",
            OpenClawSeq = 1,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "a response",
            State = "final"
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-a"));

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-b", Status = "started" });
        await provider.SendMessageAsync("main", "b");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-b"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "b",
            State = "final",
            OpenClawId = "gateway-b",
            OpenClawSeq = 2,
        });

        Assert.Equal(
            new[] { "a", "b" },
            snapshots[^1].Timelines["main"].Entries
                .Where(e => e.Kind == ChatTimelineItemKind.User)
                .Select(e => e.Text)
                .ToArray());

        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "a",
                    Ts = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds(),
                    OpenClawSeq = 1
                },
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "b",
                    Ts = DateTimeOffset.UtcNow.AddMinutes(-4).ToUnixTimeMilliseconds(),
                    OpenClawSeq = 2
                },
            }
        });
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var userTexts = snapshots[^1].Timelines["main"].Entries
            .Where(e => e.Kind == ChatTimelineItemKind.User)
            .Select(e => e.Text)
            .ToArray();
        Assert.Equal(new[] { "a", "b" }, userTexts);
    }

    [Fact]
    public async Task LoadHistoryAsync_KeepsSecondIdenticalQueuedPromptWhenHistoryContainsOneMatch()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-same-1", Status = "started" });
        await provider.SendMessageAsync("main", "same");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-same-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first same response",
            State = "final"
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-same-1"));

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-same-2", Status = "started" });
        await provider.SendMessageAsync("main", "same");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-same-2"));

        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "same",
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    OpenClawSeq = 1
                },
            }
        });
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var userTexts = snapshots[^1].Timelines["main"].Entries
            .Where(e => e.Kind == ChatTimelineItemKind.User)
            .Select(e => e.Text)
            .ToArray();
        Assert.Equal(new[] { "same", "same" }, userTexts);
    }

    [Fact]
    public async Task LoadHistoryAsync_DoesNotDropFreshIdenticalLocalPromptForStaleHistoryRow()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-same", Status = "started" });
        await provider.LoadAsync();

        await provider.SendMessageAsync("main", "same");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-same"));
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "same",
                    Ts = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds(),
                },
            }
        });
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        Assert.Equal(2, snapshots[^1].Timelines["main"].Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "same"));
    }

    [Fact]
    public async Task SessionResetCompletion_ClearsThreadTimelineAndIgnoresStaleHistory()
    {
        var historyTcs = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => historyTcs.Task;
        await provider.LoadAsync();
        var historyTask = provider.LoadHistoryAsync("main");
        await provider.SendMessageAsync("main", "hi");
        snapshots.Clear();

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var resetSnapshot = snapshots[^1];
        Assert.Empty(resetSnapshot.Timelines["main"].Entries);
        Assert.True(resetSnapshot.Timelines["main"].HistoryLoaded);

        historyTcs.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "assistant",
                    Text = "old history",
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }
            }
        });
        await historyTask;

        var latest = snapshots[^1];
        Assert.Empty(latest.Timelines["main"].Entries);
        Assert.True(latest.Timelines["main"].HistoryLoaded);

        await provider.SendMessageAsync("main", "after reset");

        latest = snapshots[^1];
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset");
        Assert.Empty(GetQueuedMessages(latest, "main"));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "after reset",
            State = "final"
        });

        latest = snapshots[^1];
        var entry = Assert.Single(latest.Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.User, entry.Kind);
        Assert.Equal("after reset", entry.Text);
    }

    [Fact]
    public async Task Reset_TerminalBeforeEcho_PublishesIdleSnapshotAndSendsQueuedFollowUp()
    {
        Func<Task>? drain = null;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });

            await provider.SendMessageAsync("main", "hello");
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            await provider.SendMessageAsync("main", "next");
            Assert.Equal(["hello"], bridge.SentMessages);
            Assert.Contains(GetQueuedMessages(snapshots[^1], "main"), queued => queued.Text == "next");

            var when = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
            start.Ts = when;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "new-run");
            end.Ts = when + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            Assert.Equal(["hello"], bridge.SentMessages);

            snapshots.Clear();
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = when + 2,
            });

            Assert.NotEmpty(snapshots);
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            Assert.NotNull(drain);
            await drain!();
            Assert.Equal(["hello", "next"], bridge.SentMessages);
        }
    }

    [Fact]
    public async Task Reset_TerminalBeforeEcho_LateFinalDoesNotEndTheQueuedFollowUp()
    {
        Func<Task>? drain = null;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");

            var when = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
            start.Ts = when;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "new-run");
            end.Ts = when + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = when + 2,
            });
            await drain!();
            Assert.Equal(["hello", "next"], bridge.SentMessages);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "final",
                Text = "late hello reply",
                RunId = "new-run",
                Ts = when + 3,
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.True(timeline.TurnActive);
            Assert.Contains(timeline.Entries, entry => entry.Text == "late hello reply");
        }
    }

    [Fact]
    public async Task Reset_TerminalBeforeEcho_RunlessSkewedFinalDoesNotEndTheQueuedFollowUp()
    {
        Func<Task>? drain = null;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");

            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            Assert.Equal(["hello", "next"], bridge.SentMessages);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "final",
                Text = "skewed hello reply",
                Ts = skewed + 3,
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.True(timeline.TurnActive);
            Assert.Contains(timeline.Entries, entry => entry.Text == "skewed hello reply");
        }
    }

    [Fact]
    public async Task Reset_TerminalBeforeEcho_RunlessSkewedDeltaDoesNotStreamOnTheFollowUp()
    {
        Func<Task>? drain = null;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");

            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            Assert.Equal(["hello", "next"], bridge.SentMessages);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "delta",
                Text = "old hello stream",
                Ts = skewed + 3,
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.True(timeline.TurnActive);
            Assert.DoesNotContain(timeline.Entries, entry => entry.Text == "old hello stream");
        }
    }

    [Fact]
    public async Task Reset_TerminalBeforeEcho_SavedFinalForSettledRunDoesNotEndTheFollowUp()
    {
        Func<Task>? drain = null;
        var session = MainSession();
        session.SessionId = "main-session";
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { session },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");

            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            Assert.Equal(["hello", "next"], bridge.SentMessages);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "final",
                Text = "saved hello reply",
                IsTranscriptSnapshot = true,
                PersistedRunId = "skewed-run",
                TranscriptSessionId = "main-session",
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.True(timeline.TurnActive);
            Assert.Contains(timeline.Entries, entry => entry.Text == "saved hello reply");
        }
    }

    [Fact]
    public async Task Reset_SavedFinalBeforeResetCutoff_StaysVisibleAfterTheFollowUpStarts()
    {
        Func<Task>? drain = null;
        var session = MainSession();
        session.SessionId = "main-session";
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { session },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");

            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            var nextStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "next-run");
            nextStart.Ts = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            bridge.RaiseAgent(nextStart);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "final",
                Text = "saved hello reply",
                IsTranscriptSnapshot = true,
                PersistedRunId = "skewed-run",
                TranscriptSessionId = "main-session",
                Ts = skewed + 3,
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.True(timeline.TurnActive);
            Assert.Contains(timeline.Entries, entry => entry.Text == "saved hello reply");
        }
    }

    [Fact]
    public async Task Reset_RetiredRunFallbackDoesNotReleaseTheQueuedFollowUp()
    {
        Func<Task>? drain = null;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var before = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var oldStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run");
            oldStart.Ts = before;
            bridge.RaiseAgent(oldStart);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");

            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run");
            end.Ts = before + 1;
            bridge.RaiseAgent(end);
            var duplicate = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run");
            duplicate.Ts = before + 2;
            bridge.RaiseAgent(duplicate);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds(),
            });
            var fallback = MakeAgentEvent("lifecycle", """{"phase":"fallback_step"}""", runId: "old-run");
            fallback.Ts = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            bridge.RaiseAgent(fallback);

            Assert.Equal(["hello"], bridge.SentMessages);
            Assert.Null(drain);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(
                GetQueuedMessages(snapshots[^1], "main"),
                queued => queued.Text == "next");

            var helloStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "hello-run");
            helloStart.Ts = before + 3;
            var helloEnd = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "hello-run");
            helloEnd.Ts = before + 4;
            bridge.RaiseAgent(helloStart);
            bridge.RaiseAgent(helloEnd);
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        }
    }

    [Fact]
    public async Task Reset_EchoAfterRetainedEnd_LeavesTheCompletedTurnIdle()
    {
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "hello-run", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main",
        });

        var hello = provider.SendMessageReportingAcceptanceAsync("main", "hello");
        try
        {
            await WaitForConditionAsync(() => sendStarted.Task.IsCompleted);
            await provider.SendMessageAsync("main", "next");
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "hello-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "hello-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });

            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(GetQueuedMessages(snapshots[^1], "main"), queued => queued.Text == "next");
        }
        finally
        {
            releaseSend.TrySetResult();
            await hello;
        }
    }

    [Fact]
    public async Task Reset_LiveFinalAfterSavedFinal_DoesNotRepeatTheReply()
    {
        Func<Task>? drain = null;
        var session = MainSession();
        session.SessionId = "main-session";
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { session },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            var nextStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "next-run");
            nextStart.Ts = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            bridge.RaiseAgent(nextStart);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "saved hello reply",
                IsTranscriptSnapshot = true,
                PersistedRunId = "skewed-run",
                TranscriptSessionId = "main-session",
                OpenClawId = "saved-hello-1",
                OpenClawSeq = 4,
                Ts = skewed + 3,
            });
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                RunId = "skewed-run",
                Role = "assistant",
                State = "final",
                Text = "saved hello reply",
                Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });

            var replies = snapshots[^1].Timelines["main"].Entries
                .Where(entry => entry.Text == "saved hello reply")
                .ToArray();
            Assert.Single(replies);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        }
    }

    [Fact]
    public async Task Reset_SavedTranscriptWithoutState_StaysVisibleAfterTheFollowUpStarts()
    {
        Func<Task>? drain = null;
        var session = MainSession();
        session.SessionId = "main-session";
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { session },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            var nextStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "next-run");
            nextStart.Ts = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            bridge.RaiseAgent(nextStart);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "saved hello reply",
                IsTranscriptSnapshot = true,
                PersistedRunId = "skewed-run",
                TranscriptSessionId = "main-session",
                OpenClawId = "saved-hello-1",
                OpenClawSeq = 4,
                Ts = skewed + 3,
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.True(timeline.TurnActive);
            Assert.Contains(timeline.Entries, entry => entry.Text == "saved hello reply");
        }
    }

    [Fact]
    public async Task Reset_LateRunlessFinal_DoesNotEndTheFollowUp()
    {
        Func<Task>? drain = null;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            var nextStartedAt = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var nextStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "next-run");
            nextStart.Ts = nextStartedAt;
            bridge.RaiseAgent(nextStart);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "final",
                Text = "late hello",
                Ts = nextStartedAt - 500,
            });

            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(snapshots[^1].Timelines["main"].Entries, entry => entry.Text == "late hello");
        }
    }

    [Fact]
    public async Task Reset_CurrentRunlessFinal_EndsTheFollowUp()
    {
        Func<Task>? drain = null;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            queueDrainScheduler: work =>
            {
                drain = work;
                return Task.CompletedTask;
            });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");
            await provider.SendMessageAsync("main", "next");
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            await drain!();
            var nextStartedAt = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var nextStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "next-run");
            nextStart.Ts = nextStartedAt;
            bridge.RaiseAgent(nextStart);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "final",
                Text = "current answer",
                Ts = nextStartedAt + 500,
            });

            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(snapshots[^1].Timelines["main"].Entries, entry => entry.Text == "current answer");
        }
    }

    [Fact]
    public async Task Reset_EndBeforeStart_PublishesSettledSnapshotAndIgnoresReplay()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");

            var when = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "new-run");
            end.Ts = when;
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
            start.Ts = when + 1;
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = when + 2,
            });
            snapshots.Clear();
            bridge.RaiseAgent(start);

            Assert.NotEmpty(snapshots);
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
            var published = snapshots.Count;
            var replay = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
            replay.Ts = when + 3;
            bridge.RaiseAgent(replay);
            Assert.Equal(published, snapshots.Count);
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        }
    }

    [Fact]
    public async Task Reset_RetainedError_KeepsRunIdentityForTheFailureNotice()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");

            var when = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
            start.Ts = when;
            var error = MakeAgentEvent(
                "lifecycle",
                """{"phase":"error","message":"gateway failed"}""",
                runId: "new-run");
            error.Ts = when + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(error);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = when + 2,
            });

            var errorRow = Assert.Single(
                snapshots[^1].Timelines["main"].Entries,
                entry => entry.Text == "gateway failed");
            var metadata = provider.GetEntryMetadata("main")[errorRow.Id];
            Assert.Equal("new-run", metadata.LiveRunId);
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(when + 1).ToLocalTime(),
                metadata.Timestamp);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                IsTranscriptSnapshot = true,
                Presentation = new(RunFailure: new("new-run", "Durable failure")),
            });

            var entries = snapshots[^1].Timelines["main"].Entries;
            Assert.DoesNotContain(entries, entry => entry.Text == "gateway failed");
            Assert.Contains(entries, entry => entry.Text == "Durable failure");
        }
    }

    [Theory]
    [InlineData("skewed-run")]
    [InlineData(null)]
    public async Task Reset_RetainedEnd_KeepsTheSkewedFinalReplyForThatRun(string? finalRunId)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            await provider.SendMessageAsync("main", "hello");

            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "skewed-run");
            start.Ts = skewed;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "skewed-run");
            end.Ts = skewed + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                Text = "hello",
                Ts = skewed + 2,
            });
            Assert.False(snapshots[^1].Timelines["main"].TurnActive);

            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                State = "final",
                Text = "skewed reply",
                RunId = finalRunId,
                Ts = skewed + 3,
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.False(timeline.TurnActive);
            Assert.Single(
                timeline.Entries,
                entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                         entry.Text == "skewed reply");
        }
    }

    [Fact]
    public async Task Reset_RemoteUserAfterRetainedEnd_KeepsThatTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });

            var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run");
            start.Ts = fresh;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "remote-run");
            end.Ts = fresh + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                State = "final",
                Text = "fresh remote user",
                Ts = fresh,
                OpenClawId = "remote-user",
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.Single(
                timeline.Entries,
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "fresh remote user");
            Assert.True(timeline.TurnActive);
        }
    }

    [Fact]
    public async Task Reset_RemoteUserAfterRetainedEnd_SavedRunIdReturnsToSend()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });

            var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run");
            start.Ts = fresh;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "remote-run");
            end.Ts = fresh + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                State = "final",
                Text = "saved remote user",
                Ts = fresh,
                OpenClawId = "remote-user",
                Presentation = new(RunId: "remote-run"),
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.Contains(timeline.Entries, entry => entry.Text == "saved remote user");
            Assert.False(timeline.TurnActive);
        }
    }

    [Fact]
    public async Task Reset_RemoteBackfillAfterRetainedEnd_KeepsThatTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "timestamp-less remote user",
                    Ts = 0,
                    OpenClawId = "remote-user",
                },
            ]
        });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });

            var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "backfill-run");
            start.Ts = fresh;
            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "backfill-run");
            end.Ts = fresh + 1;
            bridge.RaiseAgent(start);
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                State = "final",
                Text = "timestamp-less remote user",
                Ts = 0,
                OpenClawId = "remote-user",
            });

            await WaitForConditionAsync(
                () => snapshots.Count > 0 &&
                      snapshots[^1].Timelines["main"].Entries.Any(entry =>
                          entry.Kind == ChatTimelineItemKind.User &&
                          entry.Text == "timestamp-less remote user"),
                attempts: 200);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        }
    }

    [Fact]
    public async Task Reset_RemoteUserBeforeStartAfterRetainedEnd_KeepsThatTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "remote user before start",
                    Ts = fresh,
                    OpenClawId = "remote-user",
                },
            ]
        });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });

            var end = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "remote-run");
            end.Ts = fresh + 1;
            bridge.RaiseAgent(end);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                State = "final",
                Text = "remote user before start",
                Ts = fresh,
                OpenClawId = "remote-user",
            });
            var start = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run");
            start.Ts = fresh;
            bridge.RaiseAgent(start);

            await WaitForConditionAsync(
                () => snapshots.Count > 0 &&
                      snapshots[^1].Timelines["main"].Entries.Any(entry =>
                          entry.Kind == ChatTimelineItemKind.User &&
                          entry.Text == "remote user before start"),
                attempts: 200);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        }
    }

    [Fact]
    public async Task Reset_RemoteUserForANewerRun_KeepsThatTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });

            var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var startA = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a");
            startA.Ts = fresh;
            var endA = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-a");
            endA.Ts = fresh + 1;
            var startB = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-b");
            startB.Ts = fresh + 2;
            bridge.RaiseAgent(startA);
            bridge.RaiseAgent(endA);
            bridge.RaiseAgent(startB);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                State = "final",
                Text = "remote user for run b",
                RunId = "run-b",
                Ts = fresh + 3,
                OpenClawId = "remote-user-b",
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.Single(
                timeline.Entries,
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "remote user for run b");
            Assert.True(timeline.TurnActive);
        }
    }

    [Fact]
    public async Task Reset_RemoteUserForANewerRunWithoutRunId_KeepsThatTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });

            var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var startA = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a");
            startA.Ts = fresh;
            var endA = MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-a");
            endA.Ts = fresh + 1;
            var startB = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-b");
            startB.Ts = fresh + 2;
            bridge.RaiseAgent(startA);
            bridge.RaiseAgent(endA);
            bridge.RaiseAgent(startB);
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "user",
                State = "final",
                Text = "remote user for run b",
                Ts = fresh + 3,
                OpenClawId = "remote-user-b",
            });

            var timeline = snapshots[^1].Timelines["main"];
            Assert.Single(
                timeline.Entries,
                entry => entry.Kind == ChatTimelineItemKind.User &&
                         entry.Text == "remote user for run b");
            Assert.True(timeline.TurnActive);
        }
    }

    [Fact]
    public async Task SessionResetCompletion_SameSessionReloadShowsOnlyNewInterval()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static ChatMessageInfo Row(string role, string text, int seq, int rawSeq, long ts, string? kind = null) => new()
        {
            SessionKey = "main", Role = role, Text = text, OpenClawId = $"row-{rawSeq}", OpenClawSeq = seq,
            OpenClawKind = kind, Ts = ts,
            Presentation = new ChatMessagePresentation(TranscriptPosition: new("manual-reset-transcript", rawSeq))
        };
        var history = new[]
        {
            Row("user", "Before reset question", 1, 1, now - 60_000),
            Row("assistant", "Before reset answer", 2, 2, now - 55_000),
        };
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main", SessionId = "same-session", Messages = history
        });
        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");
        Assert.Equal(["Before reset question", "Before reset answer"],
            snapshots[^1].Timelines["main"].Entries.Select(e => e.Text));

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult { Method = "sessions.reset", Ok = true, Key = "main" });
        // A manual reset keeps the session ID and restarts the history page sequence after its reset row.
        history =
        [
            Row("system", "Reset", 1, 3, now, kind: "reset"),
            Row("user", "After reset question", 2, 4, now + 1_000),
        ];
        await provider.LoadHistoryAsync("main", force: true);

        Assert.Equal(["Reset", "After reset question"], snapshots[^1].Timelines["main"].Entries.Select(e => e.Text));
    }

    [Fact]
    public async Task SessionResetCompletion_DropsLiveEventsFromPreResetSubmittedRun()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        var historyCalls = 0;
        bridge.HistoryBehavior = _ => { historyCalls++; return Task.FromResult(new ChatHistoryInfo { SessionKey = "main" }); };
        await provider.LoadAsync();
        historyCalls = 0;
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        snapshots.Clear();

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"stale agent"}""", runId: "old-run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "stale chat"
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));
        for (var i = 0; i < 20 && historyCalls == 0; i++)
            await Task.Delay(10);

        var latest = snapshots[^1];
        Assert.Empty(latest.Timelines["main"].Entries);
        Assert.True(historyCalls > 0);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "new remote message",
            Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds()
        });
        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "new remote message",
            Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds()
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "new response"
        });

        latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "new remote message");
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "new response");
    }

    [Fact]
    public async Task SessionResetCompletion_AbortsAndSuppressesLiveFramesFromPreResetSubmittedQueuedSend()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        var historyCalls = 0;
        bridge.HistoryBehavior = _ => { historyCalls++; return Task.FromResult(new ChatHistoryInfo { SessionKey = "main" }); };
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-a", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-b", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-fresh", Status = "started" });
        await provider.LoadAsync();
        historyCalls = 0;
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        await provider.SendMessageAsync("main", "b");
        await provider.SendMessageAsync("main", "c");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-a"));

        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);
        Assert.Equal(new[] { "a", "b" }, bridge.SentMessages);

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var resetSnapshot = snapshots[^1];
        Assert.Empty(resetSnapshot.Timelines["main"].Entries);
        Assert.Empty(GetQueuedMessages(resetSnapshot, "main"));

        var staleTs = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "b",
            Ts = staleTs
        });
        var staleStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-b");
        staleStart.Ts = staleTs;
        bridge.RaiseAgent(staleStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "stale response",
            Ts = staleTs
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-b"));

        var latest = snapshots[^1];
        Assert.Empty(latest.Timelines["main"].Entries);
        Assert.Equal(new[] { "a", "b" }, bridge.SentMessages);
        for (var i = 0; i < 20 && !bridge.AbortedRunIds.Contains("run-b"); i++)
            await Task.Delay(10);
        Assert.Contains("run-b", bridge.AbortedRunIds);
        Assert.DoesNotContain("run-c", bridge.AbortedRunIds);
        for (var i = 0; i < 20 && historyCalls == 0; i++)
            await Task.Delay(10);
        Assert.True(historyCalls > 0);

        await provider.SendMessageAsync("main", "fresh");
        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-fresh");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh response",
            Ts = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds()
        });

        latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh response");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionResetCompletion_ShowsPersistedSubmittedRunFromForcedHistoryReload(
        bool historyInFlight)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        var historyCalls = 0;
        var includePersisted = false;
        var staleHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var holdNextHistory = false;
        bridge.HistoryBehavior = _ =>
        {
            historyCalls++;
            if (holdNextHistory)
            {
                holdNextHistory = false;
                return staleHistory.Task;
            }
            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = includePersisted
                    ? new[]
                    {
                        new ChatMessageInfo
                        {
                            SessionKey = "main",
                            Role = "user",
                            Text = "b",
                            State = "final"
                        },
                        new ChatMessageInfo
                        {
                            SessionKey = "main",
                            Role = "assistant",
                            Text = "persisted response",
                            State = "final"
                        }
                    }
                    : Array.Empty<ChatMessageInfo>()
            });
        };
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-a", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-b", Status = "started" });
        await provider.LoadAsync();
        historyCalls = 0;
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        await provider.SendMessageAsync("main", "b");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-a"));
        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);
        Assert.Equal(new[] { "a", "b" }, bridge.SentMessages);

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "b",
            Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds()
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "live stale response",
            Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds()
        });

        Assert.Empty(snapshots[^1].Timelines["main"].Entries);

        var initialLoad = Task.CompletedTask;
        if (historyInFlight)
        {
            holdNextHistory = true;
            initialLoad = provider.LoadHistoryAsync("main", force: true);
            Assert.Equal(1, historyCalls);
        }

        includePersisted = true;
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-b"));
        if (historyInFlight)
        {
            Assert.Equal(1, historyCalls);
            staleHistory.SetResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = Array.Empty<ChatMessageInfo>()
            });
        }
        await initialLoad;
        for (var i = 0; i < 20; i++)
        {
            if (historyCalls > 0 &&
                snapshots[^1].Timelines["main"].Entries.Any(e =>
                    e.Kind == ChatTimelineItemKind.Assistant &&
                    e.Text == "persisted response"))
            {
                break;
            }
            await Task.Delay(10);
        }

        Assert.Equal(historyInFlight ? 2 : 1, historyCalls);
        var latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "b");
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "persisted response");
        Assert.DoesNotContain(latest.Timelines["main"].Entries, e => e.Text == "live stale response");
    }

    [Fact]
    public async Task SessionResetCompletion_TimestamplessRemoteUserCanOpenGateViaHistoryBackfill()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "remote no timestamp",
                    Ts = 0
                }
            }
        });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "remote no timestamp",
            Ts = 0
        });

        for (var i = 0; i < 20; i++)
        {
            if (snapshots.Count > 0 &&
                snapshots[^1].Timelines["main"].Entries.Any(e =>
                    e.Kind == ChatTimelineItemKind.User &&
                    e.Text == "remote no timestamp"))
            {
                break;
            }
            await Task.Delay(10);
        }

        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "remote response"
        });

        var latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "remote no timestamp");
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "remote response");
    }

    [Fact]
    public async Task SessionResetCompletion_DuplicateBackfillMergesAndOpensBufferedLifecycleGate()
    {
        var remoteTimestamp = DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeMilliseconds();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "[media attached: media://inbound/reset.pdf (application/pdf)]\nremote after reset",
                    Ts = remoteTimestamp,
                    OpenClawId = "reset-user",
                    OpenClawSeq = 41,
                },
            ],
        });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main",
        });
        snapshots.Clear();

        // Insert the projected row without reset proof, then buffer the
        // lifecycle start before the reset-aware duplicate backfill arrives.
        await provider.FetchRemoteUserMessageForTestsAsync("main", openResetGateOnSuccess: false);
        var pendingStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "reset-remote-run");
        pendingStart.Ts = remoteTimestamp + 1;
        bridge.RaiseAgent(pendingStart);
        snapshots.Clear();

        await provider.FetchRemoteUserMessageForTestsAsync("main", openResetGateOnSuccess: true);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "reset gate opened",
            State = "final",
            Ts = remoteTimestamp + 2,
        });

        var latest = snapshots[^1].Timelines["main"];
        var user = Assert.Single(latest.Entries, entry => entry.Kind == ChatTimelineItemKind.User);
        Assert.Equal("remote after reset", user.Text);
        Assert.Single(provider.GetEntryMetadata("main")[user.Id].Attachments!);
        Assert.Contains(latest.Entries, entry =>
            entry.Kind == ChatTimelineItemKind.Assistant &&
            entry.Text == "reset gate opened");
    }

    [Fact]
    public async Task SessionResetCompletion_LocalSendDoesNotReopenGateForStaleChatFrames()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run" });
        await provider.SendMessageAsync("main", "after reset local");
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "stale user echo"
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "stale assistant"
        });

        var latest = await provider.LoadAsync();
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset local");
        Assert.Empty(GetQueuedMessages(latest, "main"));
        Assert.DoesNotContain(latest.Timelines["main"].Entries, e =>
            e.Text.Contains("stale", StringComparison.Ordinal));

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run-2" });
        await provider.SendMessageAsync("main", "second after reset");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "second after reset"
        });

        latest = await provider.LoadAsync();
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset local");
        Assert.Equal("second after reset", Assert.Single(GetQueuedMessages(latest, "main")).Text);

        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh assistant"
        });

        latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh assistant");
    }

    [Fact]
    public async Task SessionResetCompletion_LateUnknownLifecycleStartDoesNotReopenGate()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var staleStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run");
        staleStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(staleStart);
        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"stale old run"}""", runId: "old-run"));

        var latest = snapshots[^1];
        Assert.Empty(latest.Timelines["main"].Entries);

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run" });
        await provider.SendMessageAsync("main", "after reset local");
        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh response"
        });

        latest = snapshots[^1];
        Assert.DoesNotContain(latest.Timelines["main"].Entries, e =>
            e.Text.Contains("stale", StringComparison.Ordinal));
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh response");
    }

    [Fact]
    public async Task SessionResetCompletion_DropsLatePreResetAgentEventAfterGateOpens()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        var preResetTs = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
        var resetTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run" });
        await provider.SendMessageAsync("main", "after reset local");
        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
        freshStart.Ts = resetTs + 2_000;
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh response",
            Ts = resetTs + 2_000
        });

        var staleAgent = MakeAgentEvent("reasoning", """{"delta":"stale agent after gate"}""");
        staleAgent.Ts = preResetTs;
        bridge.RaiseAgent(staleAgent);

        var latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh response");
        Assert.DoesNotContain(latest.Timelines["main"].Entries, e =>
            e.Text.Contains("stale agent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SessionResetCompletion_LifecycleStartBeforeSendResultOpensAfterRunAccepted()
    {
        var sendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var sendTask = provider.SendMessageAsync("main", "after reset local");
        var earlyStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
        earlyStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(earlyStart);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run" });
        sendGate.SetResult();
        await sendTask;

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh response"
        });

        var latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset local");
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh response");
    }

    [Fact]
    public async Task SessionResetCompletion_PreResetSendResultAfterResetDoesNotReopenGate()
    {
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) =>
        {
            sendStarted.TrySetResult();
            return sendGate.Task;
        };
        await provider.LoadAsync();

        var staleSendTask = provider.SendMessageAsync("main", "before reset");
        await sendStarted.Task;
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        snapshots.Clear();

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "old-run" });
        sendGate.SetResult();
        await staleSendTask;

        Assert.Contains("old-run", bridge.AbortedRunIds);

        var staleStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run");
        staleStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(staleStart);
        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"stale old run"}""", runId: "old-run"));

        var latest = snapshots.Count > 0 ? snapshots[^1] : await provider.LoadAsync();
        Assert.Empty(latest.Timelines["main"].Entries);
    }

    [Fact]
    public async Task SessionResetCompletion_PreResetSendAckDoesNotClearNewQueuedMessage()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) =>
        {
            sendCount++;
            if (sendCount == 1)
            {
                firstStarted.TrySetResult();
                return firstGate.Task;
            }
            return secondGate.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "old-run", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run", Status = "started" });
        await provider.LoadAsync();
        snapshots.Clear();

        var firstSend = provider.SendMessageAsync("main", "before reset");
        await firstStarted.Task;
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "before reset");
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));

        var secondSend = provider.SendMessageAsync("main", "after reset");
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset");
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));

        firstGate.SetResult();
        await firstSend;

        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset");
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));

        secondGate.SetResult();
        await secondSend;

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
    }

    [Fact]
    public async Task SessionResetCompletion_PostResetSendWithoutRunIdCanOpenOnFreshLifecycleStart()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.SendMessageAsync("main", "after reset local");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "after reset local"
        });

        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "gateway-run");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh response"
        });

        var latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset local");
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh response");
    }

    [Fact]
    public async Task SessionResetCompletion_ProductionSubmissionAcceptsSkewedLifecycleAndFinal()
    {
        const string marker = "production skew marker";
        const string response = "production skew terminal";
        using var activities = new ChatActivityCollector();
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) =
            CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.LoadAsync();
        var skewedStartTs = DateTimeOffset.UtcNow
            .AddSeconds(-5)
            .ToUnixTimeMilliseconds();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var sendTask = provider.SendMessageAsync("main", marker);
        await sendStarted.Task;
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "skewed-run");
        start.Ts = skewedStartTs;
        bridge.RaiseAgent(start);
        var early = MakeAgentEvent(
            "reasoning",
            """{"delta":"early skewed assistant"}""",
            runId: "skewed-run");
        early.Ts = skewedStartTs + 1;
        bridge.RaiseAgent(early);
        releaseSend.TrySetResult();
        await sendTask;

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = marker,
            Ts = skewedStartTs + 2,
            OpenClawId = "user-skewed",
            OpenClawSeq = 1,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = response,
            Ts = skewedStartTs + 3,
            OpenClawId = "assistant-skewed",
            OpenClawSeq = 2,
        });

        var terminal = snapshots[^1].Timelines["main"];
        Assert.False(terminal.TurnActive);
        Assert.DoesNotContain(
            terminal.Entries,
            entry => entry.Text.Contains(
                "early skewed assistant",
                StringComparison.Ordinal));
        Assert.Single(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.Single(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == response);
        Assert.Single(
            activities.Stopped,
            activity =>
                activity.OperationName == ChatTelemetryTracker.TurnSpanName);

        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = marker,
                    Ts = skewedStartTs + 2,
                    OpenClawId = "user-skewed",
                    OpenClawSeq = 1,
                },
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "assistant",
                    State = "final",
                    Text = response,
                    Ts = skewedStartTs + 3,
                    OpenClawId = "assistant-skewed",
                    OpenClawSeq = 2,
                },
            ]
        });
        await provider.LoadHistoryAsync(
            "main",
            force: true,
            authoritative: true);
        var replay = snapshots[^1].Timelines["main"];
        Assert.Single(
            replay.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.Single(
            replay.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == response);
        Assert.Single(
            activities.Stopped,
            activity =>
                activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_ExactEchoOverridesMismatchedAcceptedRun()
    {
        const string marker = "accepted mismatch marker";
        var (bridge, provider, snapshots, _) =
            CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "response-run",
            Status = "started",
        });
        await provider.LoadAsync();
        var skewedTs = DateTimeOffset.UtcNow
            .AddSeconds(-5)
            .ToUnixTimeMilliseconds();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        await provider.SendMessageAsync("main", marker);

        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "gateway-run");
        start.Ts = skewedTs;
        bridge.RaiseAgent(start);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = marker,
            Ts = skewedTs + 1,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "accepted mismatch terminal",
            Ts = skewedTs + 2,
        });

        var latest = snapshots[^1].Timelines["main"];
        Assert.False(latest.TurnActive);
        Assert.Single(
            latest.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.Single(
            latest.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == "accepted mismatch terminal");
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_FallbackStepUsesExactEchoTimestampFloor()
    {
        const string marker = "fallback step marker";
        var (bridge, provider, snapshots, _) =
            CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.LoadAsync();
        var lifecycleTimestamp = DateTimeOffset.UtcNow
            .AddSeconds(-5)
            .ToUnixTimeMilliseconds();
        var echoTimestamp = lifecycleTimestamp - 500;
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        await provider.SendMessageAsync("main", marker);

        var fallback = MakeAgentEvent(
            "lifecycle",
            """{"phase":"fallback_step"}""",
            runId: "fallback-run");
        fallback.Ts = lifecycleTimestamp;
        bridge.RaiseAgent(fallback);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = marker,
            Ts = echoTimestamp,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fallback terminal",
            Ts = echoTimestamp + 1,
        });

        var latest = snapshots[^1].Timelines["main"];
        Assert.False(latest.TurnActive);
        Assert.Single(
            latest.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.Single(
            latest.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == "fallback terminal");
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_FallbackStepAfterEchoSendsTheQueuedFollowUp()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "hello-run", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "next-run", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main",
        });
        await provider.SendMessageAsync("main", "hello");
        await provider.SendMessageAsync("main", "next");
        Assert.Equal(["hello"], bridge.SentMessages);

        var when = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var end = MakeAgentEvent(
            "lifecycle",
            """{"phase":"end"}""",
            runId: "new-run");
        end.Ts = when;
        bridge.RaiseAgent(end);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "hello",
            Ts = when + 1,
        });
        var fallback = MakeAgentEvent(
            "lifecycle",
            """{"phase":"fallback_step"}""",
            runId: "new-run");
        fallback.Ts = when + 2;
        bridge.RaiseAgent(fallback);

        await WaitForConditionAsync(() => bridge.SentMessages.Count == 2);
        Assert.Equal(["hello", "next"], bridge.SentMessages);
        Assert.Contains(
            snapshots,
            snapshot => snapshot.Timelines["main"].TurnActive == false);
        Assert.DoesNotContain(
            GetQueuedMessages(snapshots[^1], "main"),
            queued => queued.Text == "next" &&
                queued.SendState == ChatQueuedMessageSendState.Queued);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_RunFloorDoesNotAdmitPreResetUserFrames()
    {
        const string marker = "user floor marker";
        const string delayedUser = "delayed unrelated user";
        const string freshUser = "fresh remote user";
        const string response = "same-run terminal";
        using var activities = new ChatActivityCollector();
        var (bridge, provider, snapshots, _) =
            CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.LoadAsync();
        var lifecycleTimestamp = DateTimeOffset.UtcNow
            .AddSeconds(-5)
            .ToUnixTimeMilliseconds();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        await provider.SendMessageAsync("main", marker);

        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "current-run");
        start.Ts = lifecycleTimestamp;
        bridge.RaiseAgent(start);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = marker,
            Ts = lifecycleTimestamp + 1,
            OpenClawId = "marker-user",
            OpenClawSeq = 1,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = delayedUser,
            Ts = lifecycleTimestamp + 2,
            OpenClawId = "delayed-user",
            OpenClawSeq = 2,
        });
        var sameRunFrame = MakeAgentEvent(
            "reasoning",
            """{"delta":"same-run partial"}""",
            runId: "current-run");
        sameRunFrame.Ts = lifecycleTimestamp + 3;
        bridge.RaiseAgent(sameRunFrame);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = freshUser,
            Ts = DateTimeOffset.UtcNow.AddSeconds(1)
                .ToUnixTimeMilliseconds(),
            OpenClawId = "fresh-user",
            OpenClawSeq = 3,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = response,
            Ts = lifecycleTimestamp + 4,
            OpenClawId = "assistant-final",
            OpenClawSeq = 4,
        });

        var terminal = snapshots[^1].Timelines["main"];
        Assert.False(terminal.TurnActive);
        Assert.Single(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.DoesNotContain(
            terminal.Entries,
            entry => entry.Text == delayedUser);
        Assert.Contains(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == freshUser);
        Assert.Contains(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == response);
        Assert.Single(
            activities.Stopped,
            activity =>
                activity.OperationName ==
                ChatTelemetryTracker.TurnSpanName);

        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = marker,
                    Ts = lifecycleTimestamp + 1,
                    OpenClawId = "marker-user",
                    OpenClawSeq = 1,
                },
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "assistant",
                    State = "final",
                    Text = response,
                    Ts = lifecycleTimestamp + 4,
                    OpenClawId = "assistant-final",
                    OpenClawSeq = 4,
                },
            ]
        });
        await provider.LoadHistoryAsync(
            "main",
            force: true,
            authoritative: true);
        var replay = snapshots[^1].Timelines["main"];
        Assert.Single(
            replay.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.DoesNotContain(
            replay.Entries,
            entry => entry.Text == delayedUser);
        Assert.Single(
            replay.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == response);
        Assert.Single(
            activities.Stopped,
            activity =>
                activity.OperationName ==
                ChatTelemetryTracker.TurnSpanName);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_ExactEchoSelectsNewestBufferedLifecycle()
    {
        const string marker = "newest lifecycle marker";
        const string currentOutput = "current lifecycle output";
        using var activities = new ChatActivityCollector();
        var (bridge, provider, snapshots, _) =
            CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.LoadAsync();
        var now = DateTimeOffset.UtcNow;
        var staleTimestamp = now.AddSeconds(-6).ToUnixTimeMilliseconds();
        var currentTimestamp = now.AddSeconds(-5).ToUnixTimeMilliseconds();
        var echoTimestamp = now.AddMilliseconds(-5_500)
            .ToUnixTimeMilliseconds();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        await provider.SendMessageAsync("main", marker);

        var staleStart = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "stale-run");
        staleStart.Ts = staleTimestamp;
        bridge.RaiseAgent(staleStart);
        var currentStart = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "current-run");
        currentStart.Ts = currentTimestamp;
        bridge.RaiseAgent(currentStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = marker,
            Ts = echoTimestamp,
        });

        var staleOutput = AssistantDelta("stale lifecycle output", "stale-run");
        staleOutput.Ts = echoTimestamp + 1;
        bridge.RaiseChat(staleOutput);
        var staleTerminal = MakeAgentEvent(
            "lifecycle",
            """{"phase":"error"}""",
            runId: "stale-run");
        staleTerminal.Ts = echoTimestamp + 2;
        bridge.RaiseAgent(staleTerminal);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);

        var currentFrame = AssistantDelta(currentOutput, "current-run");
        currentFrame.Ts = echoTimestamp + 3;
        bridge.RaiseChat(currentFrame);
        var currentTerminal = MakeAgentEvent(
            "lifecycle",
            """{"phase":"error"}""",
            runId: "current-run");
        currentTerminal.Ts = echoTimestamp + 4;
        bridge.RaiseAgent(currentTerminal);

        var terminal = snapshots[^1].Timelines["main"];
        Assert.False(terminal.TurnActive);
        Assert.Single(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.DoesNotContain(
            terminal.Entries,
            entry => entry.Text.Contains(
                "stale lifecycle output",
                StringComparison.Ordinal));
        Assert.Contains(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == currentOutput);
        var turn = Assert.Single(
            activities.Stopped,
            activity =>
                activity.OperationName ==
                ChatTelemetryTracker.TurnSpanName);
        Assert.Equal(
            "lifecycle_error",
            turn.GetTagItem(
                OpenClawTelemetryTagKey.Reason.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_FailedSendRemovesProductionSubmissionProof()
    {
        const string marker = "failed production marker";
        var (bridge, provider, snapshots, _) =
            CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) =>
            throw new InvalidOperationException("send rejected");
        await provider.LoadAsync();
        var skewedTs = DateTimeOffset.UtcNow
            .AddSeconds(-5)
            .ToUnixTimeMilliseconds();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.SendMessageAsync("main", marker));
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "rejected-run");
        start.Ts = skewedTs;
        bridge.RaiseAgent(start);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = marker,
            Ts = skewedTs + 1,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "must remain dropped",
            Ts = skewedTs + 2,
        });

        var latest = snapshots[^1].Timelines["main"];
        Assert.DoesNotContain(
            latest.Entries,
            entry => entry.Text == "must remain dropped");
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_ReconciledSubmittedEchoOpensBufferedLifecycleAndTerminalizesOnce()
    {
        const string marker = "controlled post-reset marker";
        const string response = "controlled terminal response";
        using var activities = new ChatActivityCollector();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.SendMessageAsync("main", marker);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));

        var state = Assert.IsType<ChatConversationState>(
            typeof(OpenClawChatDataProvider)
                .GetField(
                    "_state",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(provider));
        var queue = Assert.IsType<ChatQueueState>(
            typeof(ChatConversationState)
                .GetField(
                    "_queue",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state));
        var lifecycle = Assert.IsType<ChatLifecycleState>(
            typeof(ChatConversationState)
                .GetField(
                    "_lifecycle",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state));
        Assert.True(queue.TryConsumeLocalEcho("main", marker, out _));
        Assert.False(queue.HasPendingLocalEchoText("main", marker));

        var freshTs = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "gateway-run");
        start.Ts = freshTs;
        bridge.RaiseAgent(start);
        var early = MakeAgentEvent(
            "reasoning",
            """{"delta":"early assistant"}""",
            runId: "gateway-run");
        early.Ts = freshTs;
        bridge.RaiseAgent(early);
        Assert.DoesNotContain(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Text.Contains("early assistant", StringComparison.Ordinal));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = marker,
            Ts = freshTs,
            OpenClawId = "user-echo",
            OpenClawSeq = 1,
        });
        Assert.True(lifecycle.TryGetActiveRun("main", out var activeRun));
        Assert.Equal("gateway-run", activeRun);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = marker,
            Ts = freshTs,
            OpenClawId = "duplicate-user-echo",
            OpenClawSeq = 1,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = response,
            Ts = freshTs + 1,
            OpenClawId = "assistant-final",
            OpenClawSeq = 2,
        });

        var terminal = snapshots[^1].Timelines["main"];
        Assert.False(terminal.TurnActive);
        Assert.False(lifecycle.TryGetActiveRun("main", out _));
        Assert.Single(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.Single(
            terminal.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == response);
        Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);

        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = marker,
                    Ts = freshTs,
                    OpenClawId = "user-echo",
                    OpenClawSeq = 1,
                },
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "assistant",
                    State = "final",
                    Text = response,
                    Ts = freshTs + 1,
                    OpenClawId = "assistant-final",
                    OpenClawSeq = 2,
                },
            ]
        });
        await provider.LoadHistoryAsync(
            "main",
            force: true,
            authoritative: true);

        var replay = snapshots[^1].Timelines["main"];
        Assert.False(replay.TurnActive);
        Assert.Single(
            replay.Entries,
            entry => entry.Kind == ChatTimelineItemKind.User &&
                     entry.Text == marker);
        Assert.Single(
            replay.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == response);
        Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.TurnSpanName);

        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_ReconciledEchoDispatchesPendingAbortForBufferedLifecycle()
    {
        const string marker = "controlled abort marker";
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.SendMessageAsync("main", marker);

        var state = Assert.IsType<ChatConversationState>(
            typeof(OpenClawChatDataProvider)
                .GetField(
                    "_state",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(provider));
        var reset = Assert.IsType<ChatResetState>(
            typeof(ChatConversationState)
                .GetField(
                    "_reset",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state));
        var queue = Assert.IsType<ChatQueueState>(
            typeof(ChatConversationState)
                .GetField(
                    "_queue",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state));
        reset.AddSubmittedLocalEcho("main", marker, DateTimeOffset.UtcNow);
        Assert.True(queue.TryConsumeLocalEcho("main", marker, out _));

        var freshTs = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "gateway-run");
        start.Ts = freshTs;
        bridge.RaiseAgent(start);
        await provider.StopResponseAsync("main");
        Assert.Empty(bridge.AbortedRunIds);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = marker,
            Ts = freshTs,
            OpenClawId = "user-echo",
        });
        await WaitForConditionAsync(() =>
            bridge.AbortedRunIds.Contains("gateway-run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "delta",
            Text = "must stay suppressed",
            Ts = freshTs + 1,
        });

        Assert.Single(
            bridge.AbortedRunIds,
            runId => runId == "gateway-run");
        Assert.DoesNotContain(
            (await provider.LoadAsync()).Timelines["main"].Entries,
            entry => entry.Text.Contains(
                "must stay suppressed",
                StringComparison.Ordinal));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_RemoteUserOpenDispatchesPendingAbort()
    {
        using var activities = new ChatActivityCollector();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var freshTs = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "remote-run");
        start.Ts = freshTs;
        bridge.RaiseAgent(start);
        await provider.StopResponseAsync("main");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = "fresh remote user",
            Ts = freshTs,
            OpenClawId = "remote-user",
        });
        await WaitForConditionAsync(() =>
            bridge.AbortedRunIds.Contains("remote-run"));

        Assert.Single(
            bridge.AbortedRunIds,
            runId => runId == "remote-run");
        var end = MakeAgentEvent(
            "lifecycle",
            """{"phase":"end"}""",
            runId: "remote-run");
        end.Ts = freshTs + 1;
        bridge.RaiseAgent(end);
        Assert.DoesNotContain(
            activities.Stopped,
            activity =>
                activity.OperationName == ChatTelemetryTracker.TurnSpanName);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_AcceptedSendOpenDispatchesPendingAbort()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "accepted-run",
            Status = "started"
        });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var sendTask = provider.SendMessageAsync(
            "main",
            "accepted send marker");
        await sendStarted.Task;
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "accepted-run");
        start.Ts = DateTimeOffset.UtcNow
            .AddSeconds(2)
            .ToUnixTimeMilliseconds();
        bridge.RaiseAgent(start);
        await provider.StopResponseAsync("main");
        releaseSend.TrySetResult();
        await sendTask;
        await WaitForConditionAsync(() =>
            bridge.AbortedRunIds.Contains("accepted-run"));

        Assert.Single(
            bridge.AbortedRunIds,
            runId => runId == "accepted-run");
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_RemoteBackfillOpenDispatchesPendingAbort()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "timestamp-less remote user",
                    Ts = 0,
                    OpenClawId = "remote-user",
                },
            ]
        });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "backfill-run");
        start.Ts = DateTimeOffset.UtcNow
            .AddSeconds(2)
            .ToUnixTimeMilliseconds();
        bridge.RaiseAgent(start);
        await provider.StopResponseAsync("main");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = "timestamp-less remote user",
            Ts = 0,
            OpenClawId = "remote-user",
        });
        await WaitForConditionAsync(() =>
            bridge.AbortedRunIds.Contains("backfill-run"),
            attempts: 200);

        Assert.Single(
            bridge.AbortedRunIds,
            runId => runId == "backfill-run");
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_FailedDeferredAbortRollsBackBufferedRun()
    {
        const string marker = "controlled failed abort marker";
        const string queued = "queued while abort fails";
        var (bridge, provider, _, notifications) =
            CreateProvider(new[] { MainSession() });
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var abortStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAbort = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.AbortBehavior = async _ =>
        {
            abortStarted.TrySetResult();
            await releaseAbort.Task;
            throw new InvalidOperationException("deferred abort failed");
        };
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.SendMessageAsync("main", marker);

        var state = Assert.IsType<ChatConversationState>(
            typeof(OpenClawChatDataProvider)
                .GetField(
                    "_state",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(provider));
        var reset = Assert.IsType<ChatResetState>(
            typeof(ChatConversationState)
                .GetField(
                    "_reset",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state));
        var queue = Assert.IsType<ChatQueueState>(
            typeof(ChatConversationState)
                .GetField(
                    "_queue",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state));
        var lifecycle = Assert.IsType<ChatLifecycleState>(
            typeof(ChatConversationState)
                .GetField(
                    "_lifecycle",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!
                .GetValue(state));
        reset.AddSubmittedLocalEcho("main", marker, DateTimeOffset.UtcNow);
        Assert.True(queue.TryConsumeLocalEcho("main", marker, out _));

        var freshTs = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "gateway-run");
        start.Ts = freshTs;
        bridge.RaiseAgent(start);
        await provider.StopResponseAsync("main");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            State = "final",
            Text = marker,
            Ts = freshTs,
            OpenClawId = "user-echo",
        });
        await abortStarted.Task;
        await provider.SendMessageAsync("main", queued);
        Assert.DoesNotContain(queued, bridge.SentMessages);
        releaseAbort.TrySetResult();
        await WaitForConditionAsync(() =>
            notifications.Any(notification =>
                notification.Kind == ChatProviderNotificationKind.Error &&
                notification.Message == "deferred abort failed"));
        await WaitForConditionAsync(() =>
            bridge.SentMessages.Contains(queued),
            attempts: 200);

        Assert.False(provider.IsResponseSuppressed);
        Assert.False(lifecycle.TryGetActiveRun("main", out _));
        Assert.Single(
            bridge.AbortedRunIds,
            runId => runId == "gateway-run");
        Assert.Single(
            notifications,
            notification =>
                notification.Kind == ChatProviderNotificationKind.Error &&
                notification.Message == "deferred abort failed");
        Assert.Contains(queued, bridge.SentMessages);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DeferredAbort_AgentLifecycleFailureRollsBackRun()
    {
        var (bridge, provider, snapshots, notifications) =
            CreateProvider(new[] { MainSession() });
        bridge.AbortBehavior = _ =>
            throw new InvalidOperationException("agent abort failed");
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.LoadAsync();
        await provider.SendMessageAsync("main", "waiting for lifecycle");
        await provider.StopResponseAsync("main");

        var start = MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "gateway-run");
        start.Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bridge.RaiseAgent(start);
        await WaitForConditionAsync(() =>
            notifications.Any(notification =>
                notification.Kind == ChatProviderNotificationKind.Error &&
                notification.Message == "agent abort failed"));

        bridge.RaiseChat(AssistantDelta("accepted after rollback", "gateway-run"));

        Assert.Single(
            bridge.AbortedRunIds,
            runId => runId == "gateway-run");
        Assert.Single(
            notifications,
            notification =>
                notification.Kind == ChatProviderNotificationKind.Error &&
                notification.Message == "agent abort failed");
        Assert.Contains(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == "accepted after rollback");
        await provider.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredAbort_FailureAfterTerminalPreservesNewerRun(bool finalWhileNewerRunActive)
    {
        var releaseAbort = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task? abortWork = null;
        var (bridge, provider, snapshots, notifications) = CreateProvider(
            new[] { MainSession() },
            deferredAbortScheduler: work => abortWork = work());
        await using var lifetime = provider;
        bridge.AbortBehavior = _ => releaseAbort.Task;
        await provider.LoadAsync();
        await provider.SendMessageAsync("main", "waiting for lifecycle");
        await provider.StopResponseAsync("main");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        Assert.NotNull(abortWork);
        Assert.False(abortWork.IsCompleted);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));

        await provider.SendMessageAsync("main", "new question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        bridge.RaiseChat(AssistantDelta("Current partial", "new-run"));
        var current = snapshots[^1].Timelines["main"];
        Assert.True(current.TurnActive);
        notifications.Clear();

        releaseAbort.SetException(new InvalidOperationException("deferred abort failed"));
        await abortWork.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(current, snapshots[^1].Timelines["main"]);
        Assert.Empty(notifications);
        var oldFinal = new ChatMessageInfo
        {
            SessionKey = "main", RunId = "old-run", Role = "assistant",
            Text = "Uncancelled trailing final", State = "final",
        };
        if (finalWhileNewerRunActive)
        {
            bridge.RaiseChat(oldFinal);
            Assert.True(snapshots[^1].Timelines["main"].TurnActive);
            Assert.Contains(snapshots[^1].Timelines["main"].Entries,
                entry => entry.Text == "Current partial" && entry.IsStreaming);
            Assert.Empty(notifications);
            var beforeStaleFrames = snapshots[^1].Timelines["main"];
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
            bridge.RaiseChat(AssistantDelta("Stale resumed output", "old-run"));
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "old-run", Role = "assistant",
                Text = "Stale non-final", State = "delta",
            });
            Assert.Equal(beforeStaleFrames, snapshots[^1].Timelines["main"]);
        }
        bridge.RaiseChat(AssistantDelta("Current partial still streaming", "new-run"));
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Text == "Current partial still streaming");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "new-run", Role = "assistant",
            Text = "Current final", State = "final",
        });
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Single(notifications, notification => notification.Kind == ChatProviderNotificationKind.TurnComplete);

        if (!finalWhileNewerRunActive)
            bridge.RaiseChat(oldFinal);
        Assert.Equal(finalWhileNewerRunActive, oldFinal.IsNotificationSuppressed);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Text == "Uncancelled trailing final");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundFinal_MediaStaysOnItsOwnEntry(bool newerHasMedia)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));
        await provider.SendMessageAsync("main", "new question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "new-run", Role = "assistant",
            Text = "New stream", State = "delta",
            ContentParts = newerHasMedia ? BackgroundImage("new-image") : [],
        });
        var before = snapshots[^1].Timelines["main"];
        var currentId = before.ActiveAssistantId!;
        var currentMetadata = provider.GetEntryMetadata("main")[currentId];
        notifications.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "old-run", Role = "assistant",
            Text = "Old final", State = "final", ContentParts = BackgroundImage("old-image"),
        });

        var after = snapshots[^1].Timelines["main"];
        var oldEntry = Assert.Single(after.Entries, entry => entry.Text == "Old final");
        var metadata = provider.GetEntryMetadata("main");
        Assert.Equal("old-image", Assert.Single(metadata[oldEntry.Id].AssistantContent!.Media).Reference.ArtifactId);
        Assert.Equal(currentMetadata, metadata[currentId]);
        Assert.Equal(before.Entries.Single(entry => entry.Id == currentId),
            after.Entries.Single(entry => entry.Id == currentId));
        Assert.Equal(currentId, after.ActiveAssistantId);
        Assert.True(after.TurnActive);
        Assert.Empty(notifications);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "new-run", Role = "assistant",
            Text = "New final", State = "final",
            ContentParts = BackgroundImage("new-final-image"),
        });
        Assert.Equal("new-final-image",
            Assert.Single(provider.GetEntryMetadata("main")[currentId].AssistantContent!.Media).Reference.ArtifactId);
        Assert.Equal("old-image",
            Assert.Single(provider.GetEntryMetadata("main")[oldEntry.Id].AssistantContent!.Media).Reference.ArtifactId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BackgroundFinal_IdentitylessRetransmitIsRunScoped(bool hasMedia, bool mediaOnly)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));
        await provider.SendMessageAsync("main", "new question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        bridge.RaiseChat(AssistantDelta("New stream", "new-run"));
        notifications.Clear();
        var text = mediaOnly ? "" : "Same final";
        for (var repeat = 0; repeat < 2; repeat++)
        {
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "old-run", Role = "assistant",
                Text = text, State = "final",
                ContentParts = hasMedia ? BackgroundImage("old-image") : [],
            });
        }
        var after = snapshots[^1].Timelines["main"];
        Assert.Single(after.Entries, entry => entry.IsBackgroundFinal);
        Assert.True(after.TurnActive);
        Assert.Equal("New stream", after.Entries.Single(entry => entry.Id == after.ActiveAssistantId).Text);
        Assert.Empty(notifications);

        // Equal prose from another run is a different message, not a retransmission.
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "other-run", Role = "assistant",
            Text = text, State = "final",
            ContentParts = hasMedia ? BackgroundImage("old-image") : [],
        });
        Assert.Equal(2, snapshots[^1].Timelines["main"].Entries.Count(entry => entry.IsBackgroundFinal));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "new-run", Role = "assistant",
            Text = "New final", State = "final",
        });
        var completed = snapshots[^1].Timelines["main"];
        notifications.Clear();
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", RunId = "old-run", Role = "assistant",
            Text = text, State = "final",
            ContentParts = hasMedia ? BackgroundImage("old-image") : [],
        });
        Assert.Equal(completed, snapshots[^1].Timelines["main"]);
        Assert.Empty(notifications);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("sequence")]
    [InlineData("media")]
    public async Task BackgroundFinal_DistinctMessagesWithEqualTextArePreserved(string identity)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        await provider.LoadAsync();
        await provider.SendMessageAsync("main", "new question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        bridge.RaiseChat(AssistantDelta("New stream", "new-run"));
        for (var index = 1; index <= 2; index++)
        {
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", RunId = "old-run", Role = "assistant",
                Text = "Same final", State = "final",
                OpenClawId = identity == "id" ? $"message-{index}" : null,
                OpenClawSeq = identity == "sequence" ? index : null,
                ContentParts = identity == "media" ? BackgroundImage($"image-{index}") : [],
            });
        }
        Assert.Equal(2, snapshots[^1].Timelines["main"].Entries.Count(entry => entry.IsBackgroundFinal));
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
    }

    private static ChatMessageContentPartInfo[] BackgroundImage(string artifactId) =>
    [
        new()
        {
            Kind = ChatMessageContentPartKind.Media,
            Media = new()
            {
                Kind = ChatMediaContentKind.Image, Source = ChatMediaContentSource.Structured,
                ArtifactId = artifactId, FileName = $"{artifactId}.png",
            },
        },
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredAbort_FailureRestoresTrailingFinalRegardlessOfTerminalOrder(bool terminalBeforeFailure)
    {
        var releaseAbort = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task? abortWork = null;
        var (bridge, provider, snapshots, notifications) = CreateProvider(
            new[] { MainSession() },
            deferredAbortScheduler: work => abortWork = work());
        await using var lifetime = provider;
        bridge.AbortBehavior = _ => releaseAbort.Task;
        await provider.LoadAsync();
        await provider.SendMessageAsync("main", "waiting for lifecycle");
        await provider.StopResponseAsync("main");
        Assert.Null(abortWork);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "gateway-run"));
        Assert.NotNull(abortWork);
        Assert.False(abortWork.IsCompleted);
        Assert.Equal(new[] { "gateway-run" }, bridge.AbortedRunIds);

        if (terminalBeforeFailure)
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "gateway-run"));
        releaseAbort.SetException(new InvalidOperationException("deferred abort failed"));
        await abortWork.WaitAsync(TimeSpan.FromSeconds(10));
        if (!terminalBeforeFailure)
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "gateway-run"));

        notifications.Clear();
        var final = new ChatMessageInfo
        {
            SessionKey = "main", RunId = "gateway-run", Role = "assistant",
            Text = "Legitimate completed answer", State = "final",
        };
        bridge.RaiseChat(final);

        Assert.False(final.IsNotificationSuppressed);
        var timeline = snapshots[^1].Timelines["main"];
        Assert.False(timeline.TurnActive);
        Assert.Contains(timeline.Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                     entry.Text == "Legitimate completed answer");
        Assert.Single(notifications, notification => notification.Kind == ChatProviderNotificationKind.TurnComplete);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("reconnect")]
    [InlineData("dispose")]
    public async Task DeferredAbort_FailureAfterTerminalCannotCrossRuntimeBoundary(string boundary)
    {
        var releaseAbort = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task? abortWork = null;
        var (bridge, provider, snapshots, notifications) = CreateProvider(
            new[] { MainSession() },
            deferredAbortScheduler: work => abortWork = work());
        await using var lifetime = provider;
        bridge.AbortBehavior = _ => releaseAbort.Task;
        await provider.LoadAsync();
        await provider.SendMessageAsync("main", "waiting for lifecycle");
        await provider.StopResponseAsync("main");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        Assert.NotNull(abortWork);
        Assert.False(abortWork.IsCompleted);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));

        switch (boundary)
        {
            case "reset":
                bridge.RaiseSessionCommandCompleted(new SessionCommandResult
                {
                    Method = "sessions.reset", Ok = true, Key = "main",
                });
                break;
            case "reconnect":
                bridge.RaiseStatus(ConnectionStatus.Disconnected);
                bridge.RaiseStatus(ConnectionStatus.Connected);
                break;
            case "dispose":
                await provider.DisposeAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(boundary));
        }
        snapshots.Clear();
        notifications.Clear();
        releaseAbort.SetException(new InvalidOperationException("stale deferred abort failed"));
        await abortWork.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(snapshots);
        Assert.Empty(notifications);
        if (boundary != "dispose")
        {
            var staleFinal = new ChatMessageInfo
            {
                SessionKey = "main", RunId = "old-run", Role = "assistant",
                Text = "Stale final", State = "final",
            };
            bridge.RaiseChat(staleFinal);
            Assert.True(staleFinal.IsNotificationSuppressed);
        }
    }

    [Fact]
    public async Task DeferredAbort_StaleBeforeHandleDoesNotScheduleWork()
    {
        var scheduleCount = 0;
        var (bridge, provider, _, _) = CreateProvider(
            new[] { MainSession() },
            deferredAbortScheduler: work =>
            {
                scheduleCount++;
                return Task.CompletedTask;
            });
        var state = GetConversationState(provider);
        var token = state.CaptureHistoryToken("main");
        var generation = new ChatRuntimeGeneration(
            token.ConnectionGeneration,
            token.ResetGeneration);
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var opened = new ChatOpenedLifecycleTransition(
            MakeAgentEvent(
                "lifecycle",
                """{"phase":"start"}""",
                runId: "stale-run"),
            AllowRemoteTurn: false,
            DeferredAbortRunId: "stale-run",
            DeferredAbortCount: 1);

        InvokeHandleOpenedLifecycle(
            provider,
            "main",
            opened,
            generation);
        await Task.Delay(25);

        Assert.Equal(0, scheduleCount);
        Assert.Empty(bridge.AbortedRunIds);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DeferredAbort_ResetBeforeScheduledBodyDoesNotSendAbort()
    {
        Func<Task>? scheduledWork = null;
        var (bridge, provider, _, _) = CreateProvider(
            new[] { MainSession() },
            deferredAbortScheduler: work =>
            {
                scheduledWork = work;
                return Task.CompletedTask;
            });
        var state = GetConversationState(provider);
        var token = state.CaptureHistoryToken("main");
        var generation = new ChatRuntimeGeneration(
            token.ConnectionGeneration,
            token.ResetGeneration);
        var opened = new ChatOpenedLifecycleTransition(
            MakeAgentEvent(
                "lifecycle",
                """{"phase":"start"}""",
                runId: "stale-run"),
            AllowRemoteTurn: false,
            DeferredAbortRunId: "stale-run",
            DeferredAbortCount: 1);
        InvokeHandleOpenedLifecycle(
            provider,
            "main",
            opened,
            generation);
        Assert.NotNull(scheduledWork);

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        await scheduledWork!();

        Assert.Empty(bridge.AbortedRunIds);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task DeferredAbort_ResetDuringSuccessfulAbortSkipsStalePersistence()
    {
        Func<Task>? scheduledWork = null;
        var abortStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAbort = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, _, _) = CreateProvider(
            new[] { MainSession() },
            deferredAbortScheduler: work =>
            {
                scheduledWork = work;
                return Task.CompletedTask;
            });
        bridge.AbortBehavior = async _ =>
        {
            abortStarted.TrySetResult();
            await releaseAbort.Task;
        };
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "aborted user",
                    OpenClawId = "aborted-user-id",
                },
            ]
        });
        var state = GetConversationState(provider);
        var persistence = GetStatePersistence(provider);
        var token = state.CaptureHistoryToken("main");
        var generation = new ChatRuntimeGeneration(
            token.ConnectionGeneration,
            token.ResetGeneration);
        var opened = new ChatOpenedLifecycleTransition(
            MakeAgentEvent(
                "lifecycle",
                """{"phase":"start"}""",
                runId: "stale-run"),
            AllowRemoteTurn: false,
            DeferredAbortRunId: "stale-run",
            DeferredAbortCount: 1);
        InvokeHandleOpenedLifecycle(
            provider,
            "main",
            opened,
            generation);
        Assert.NotNull(scheduledWork);

        var work = scheduledWork!();
        await abortStarted.Task;
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        releaseAbort.TrySetResult();
        await work;

        Assert.Single(
            bridge.AbortedRunIds,
            runId => runId == "stale-run");
        Assert.False(persistence.IsMessageAborted(
            "main",
            "aborted-user-id",
            resetGeneration: 0));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task SessionResetCompletion_NoRunFallbackIgnoresBufferedStartBeforeLocalSend()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var staleStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "stale-run");
        staleStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(staleStart);
        bridge.SendResults.Enqueue(new ChatSendResult());
        await provider.SendMessageAsync("main", "after reset local");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "after reset local"
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "stale response"
        });

        var latest = await provider.LoadAsync();
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "after reset local");
        Assert.DoesNotContain(latest.Timelines["main"].Entries, e =>
            e.Text.Contains("stale", StringComparison.Ordinal));

        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "fresh-run");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh response"
        });

        latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh response");
    }

    [Fact]
    public async Task SessionResetCompletion_PreResetSendFailureAfterResetDoesNotAppendError()
    {
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) =>
        {
            sendStarted.TrySetResult();
            return sendGate.Task;
        };
        await provider.LoadAsync();

        var staleSendTask = provider.SendMessageAsync("main", "before reset");
        await sendStarted.Task;
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        snapshots.Clear();

        sendGate.SetException(new InvalidOperationException("old send failed"));
        await staleSendTask;

        var latest = snapshots.Count > 0 ? snapshots[^1] : await provider.LoadAsync();
        Assert.Empty(latest.Timelines["main"].Entries);
        Assert.DoesNotContain(notifications, n => n.Message == "old send failed");
    }

    [Fact]
    public async Task SessionResetCompletion_StaleSendFailureDoesNotClearCurrentEchoState()
    {
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleSendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) =>
        {
            if (System.Threading.Interlocked.Increment(ref sendCount) == 1)
            {
                sendStarted.TrySetResult();
                return staleSendGate.Task;
            }

            return Task.CompletedTask;
        };
        await provider.LoadAsync();

        var staleSendTask = provider.SendMessageAsync("main", "same text");
        await sendStarted.Task;
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run" });
        await provider.SendMessageAsync("main", "same text");
        snapshots.Clear();

        staleSendGate.SetException(new InvalidOperationException("old send failed"));
        await staleSendTask;

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "same text"
        });

        var latest = await provider.LoadAsync();
        Assert.Single(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "same text");
        Assert.DoesNotContain(notifications, n => n.Message == "old send failed");

        var freshStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
        freshStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(freshStart);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            State = "final",
            Text = "fresh response"
        });

        latest = snapshots[^1];
        Assert.Contains(latest.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "fresh response");
    }

    [Fact]
    public async Task SessionResetCompletion_IgnoresInFlightRemoteUserBackfill()
    {
        var backfillStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyTcs = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ =>
        {
            backfillStarted.TrySetResult();
            return historyTcs.Task;
        };
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-remote"));
        await backfillStarted.Task;
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });
        snapshots.Clear();

        historyTcs.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "old remote user",
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }
            }
        });
        await Task.Delay(100);

        var latest = snapshots.Count > 0 ? snapshots[^1] : await provider.LoadAsync();
        Assert.Empty(latest.Timelines["main"].Entries);
    }

    [Fact]
    public async Task StatusChanged_IsReflectedInSnapshotConnectionLabel()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseStatus(ConnectionStatus.Connected);
        Assert.Equal("Connected", snapshots[^1].ConnectionStatus);

        bridge.RaiseStatus(ConnectionStatus.Connecting);
        Assert.Equal("Connecting…", snapshots[^1].ConnectionStatus);

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        Assert.Equal("Disconnected", snapshots[^1].ConnectionStatus);
    }

    [Fact]
    public async Task PostDelegate_IsUsedForChangedAndNotifications()
    {
        var bridge = new FakeBridge { Sessions = new[] { MainSession() } };
        var queued = new List<Action>();
        var provider = new OpenClawChatDataProvider(bridge, post: a => queued.Add(a));
        var deliveries = new List<string>();
        provider.Changed += (_, _) => deliveries.Add("snapshot");
        provider.NotificationRequested += (_, _) => deliveries.Add("notification");

        bridge.RaiseChat(new ChatMessageInfo { SessionKey = "main", Role = "assistant", Text = "x", State = "final" });

        Assert.Empty(deliveries);
        Assert.Single(queued);
        foreach (var a in queued) a();
        Assert.Equal(["snapshot", "notification"], deliveries);
    }

    [Fact]
    public async Task PostDelegate_CoalescesBurstToLatestSnapshotPerDrain()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var postCount = 0;
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action =>
            {
                Interlocked.Increment(ref postCount);
                queued.Enqueue(action);
            });
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);
        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connecting);
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseStatus(ConnectionStatus.Disconnected);

            Assert.Equal(1, Volatile.Read(ref postCount));
            AssertSingleQueuedAction(queued)();

            var snapshot = Assert.Single(snapshots);
            Assert.Equal(ConnectionStatus.Disconnected.ToString(), snapshot.ConnectionStatus);
            Assert.Empty(queued);
        }
    }

    [Fact]
    public async Task PostDelegate_PublishesDuringCallbackScheduleExactlyOneFollowUpDrain()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var postCount = 0;
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action =>
            {
                Interlocked.Increment(ref postCount);
                queued.Enqueue(action);
            });
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, args) =>
        {
            snapshots.Add(args.Snapshot);
            if (snapshots.Count == 1)
            {
                bridge.RaiseStatus(ConnectionStatus.Connected);
                bridge.RaiseStatus(ConnectionStatus.Disconnected);
            }
        };
        await using (provider)
        {
            bridge.RaiseStatus(ConnectionStatus.Connecting);
            Assert.Equal(1, Volatile.Read(ref postCount));

            AssertSingleQueuedAction(queued)();

            Assert.Equal(2, Volatile.Read(ref postCount));
            AssertSingleQueuedAction(queued)();

            Assert.Equal(2, snapshots.Count);
            Assert.Equal("Connecting…", snapshots[0].ConnectionStatus);
            Assert.Equal(ConnectionStatus.Disconnected.ToString(), snapshots[1].ConnectionStatus);
            Assert.Empty(queued);
        }
    }

    [Fact]
    public async Task PostDelegate_ConcurrentBurstDoesNotLoseFinalSnapshot()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var postCount = 0;
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action =>
            {
                Interlocked.Increment(ref postCount);
                queued.Enqueue(action);
            });
        var snapshots = new ConcurrentQueue<ChatDataSnapshot>();
        provider.Changed += (_, args) => snapshots.Enqueue(args.Snapshot);
        await using (provider)
        {
            Parallel.For(
                0,
                512,
                index => bridge.RaiseStatus(
                    index % 2 == 0
                        ? ConnectionStatus.Connecting
                        : ConnectionStatus.Connected));
            bridge.RaiseStatus(ConnectionStatus.Disconnected);

            Assert.Equal(1, Volatile.Read(ref postCount));
            AssertSingleQueuedAction(queued)();

            var snapshot = Assert.Single(snapshots);
            Assert.Equal(ConnectionStatus.Disconnected.ToString(), snapshot.ConnectionStatus);
            Assert.Empty(queued);
        }
    }

    [Fact]
    public async Task PostDelegate_OutOfOrderPublishArrivalUsesAuthoritativeFinalSnapshot()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var postCount = 0;
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action =>
            {
                Interlocked.Increment(ref postCount);
                queued.Enqueue(action);
            });
        using var olderSnapshotBuilt = new ManualResetEventSlim();
        using var releaseOlderPublish = new ManualResetEventSlim();
        provider.BeforePublishForTests = snapshot =>
        {
            if (snapshot.ConnectionStatus == "Connecting…")
            {
                olderSnapshotBuilt.Set();
                Assert.True(releaseOlderPublish.Wait(TimeSpan.FromSeconds(10)));
            }
        };
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);
        await using (provider)
        {
            var olderPublish = Task.Run(
                () => bridge.RaiseStatus(ConnectionStatus.Connecting));
            Assert.True(olderSnapshotBuilt.Wait(TimeSpan.FromSeconds(10)));

            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            releaseOlderPublish.Set();
            await olderPublish;

            Assert.Equal(1, Volatile.Read(ref postCount));
            AssertSingleQueuedAction(queued)();

            var snapshot = Assert.Single(snapshots);
            Assert.Equal(
                ConnectionStatus.Disconnected.ToString(),
                snapshot.ConnectionStatus);
            Assert.Empty(queued);
        }
    }

    [Fact]
    public async Task PostDelegate_RapidToolAndSessionBurstUsesOneDrainAndKeepsFinalSnapshot()
    {
        const int toolCount = 64;
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var postCount = 0;
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action =>
            {
                Interlocked.Increment(ref postCount);
                queued.Enqueue(action);
            });
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);
        await using (provider)
        {
            await provider.LoadAsync();
            for (var index = 0; index < toolCount; index++)
            {
                var command = $"echo {index}";
                bridge.RaiseAgent(MakeAgentEvent(
                    "tool",
                    JsonSerializer.Serialize(new
                    {
                        phase = "start",
                        name = "powershell",
                        args = new { command },
                    })));
                bridge.RaiseAgent(MakeAgentEvent(
                    "tool",
                    JsonSerializer.Serialize(new
                    {
                        phase = "result",
                        name = "powershell",
                        args = new { command },
                    })));

                if (index % 8 == 0)
                {
                    bridge.RaiseSessions(
                    [
                        new SessionInfo
                        {
                            Key = "main",
                            IsMain = true,
                            DisplayName = $"Main session {index}",
                            Status = "active",
                        },
                    ]);
                }
            }

            bridge.RaiseSessions(
            [
                new SessionInfo
                {
                    Key = "main",
                    IsMain = true,
                    DisplayName = "Final session",
                    Status = "active",
                },
            ]);

            Assert.Equal(1, Volatile.Read(ref postCount));
            AssertSingleQueuedAction(queued)();

            var snapshot = Assert.Single(snapshots);
            Assert.Equal("Final session", Assert.Single(snapshot.Threads).Title);
            Assert.Equal(
                toolCount,
                snapshot.Timelines["main"].Entries.Count(
                    entry => entry.Kind == ChatTimelineItemKind.ToolCall));
            Assert.All(
                snapshot.Timelines["main"].Entries.Where(
                    entry => entry.Kind == ChatTimelineItemKind.ToolCall),
                entry => Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult));
            Assert.Empty(queued);
        }
    }

    [Fact]
    public async Task PostDelegate_DrainLeaseFencesAuthoritativeSnapshotRebuild()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var provider = new OpenClawChatDataProvider(bridge, post: queued.Enqueue);
        using var drainEntered = new ManualResetEventSlim();
        using var releaseDrain = new ManualResetEventSlim();
        provider.BeforePublishDrainForTests = () =>
        {
            drainEntered.Set();
            Assert.True(releaseDrain.Wait(TimeSpan.FromSeconds(10)));
        };

        bridge.RaiseStatus(ConnectionStatus.Connecting);
        var drain = AssertSingleQueuedAction(queued);
        var drainTask = Task.Factory.StartNew(
            drain,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(drainEntered.Wait(TimeSpan.FromSeconds(10)));
        var disposeTask = Task.Factory.StartNew(
            () => provider.DisposeAsync().AsTask().GetAwaiter().GetResult(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(
            SpinWait.SpinUntil(
                () => provider.PublishDisposedForTests,
                TimeSpan.FromSeconds(10)));
        Assert.False(disposeTask.IsCompleted);
        Assert.False(bridge.IsDisposed);

        releaseDrain.Set();
        await drainTask;
        await disposeTask;

        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task PostDelegate_ThrowingSnapshotSubscriberDoesNotDropNotification()
    {
        using var temp = new TempDirectory();
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        using var snapshotSaved = new ManualResetEventSlim();
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: queued.Enqueue,
            toolMetaCacheFilePath: Path.Combine(
                temp.DirectoryPath,
                "tool-metadata.json"),
            lastChatStateFilePath: Path.Combine(
                temp.DirectoryPath,
                "last-chat-state.json"),
            lastChatStateSaveDelay: TimeSpan.Zero);
        provider.SetPersistenceTestHooks(snapshotSaved.Set, null);
        var notifications = new List<ChatProviderNotification>();
        provider.Changed += (_, _) =>
            throw new InvalidOperationException("snapshot subscriber failed");
        provider.NotificationRequested +=
            (_, args) => notifications.Add(args.Notification);
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "done",
            State = "final",
        });
        var drain = AssertSingleQueuedAction(queued);

        Assert.Throws<InvalidOperationException>(drain);
        Assert.Single(
            notifications,
            notification =>
                notification.Kind ==
                ChatProviderNotificationKind.TurnComplete);
        Assert.True(snapshotSaved.Wait(TimeSpan.FromSeconds(10)));

        await provider.DisposeAsync();
    }

    [Fact]
    public async Task InlinePost_ThrowingSnapshotSubscriberDoesNotDropPairedNotification()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action => action());
        var notifications = new List<ChatProviderNotification>();
        provider.Changed += (_, _) =>
            throw new InvalidOperationException("snapshot subscriber failed");
        provider.NotificationRequested +=
            (_, args) => notifications.Add(args.Notification);

        var snapshot = await provider.LoadAsync();
        var notification = new ChatProviderNotification(
            ChatProviderNotificationKind.TurnComplete,
            "main",
            "done");
        var publish = typeof(OpenClawChatDataProvider).GetMethod(
            "Publish",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        var failure = Assert.Throws<System.Reflection.TargetInvocationException>(
            () => publish!.Invoke(provider, [snapshot, notification]));
        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Single(
            notifications,
            delivered =>
                delivered.Kind ==
                ChatProviderNotificationKind.TurnComplete);

        await provider.DisposeAsync();
    }

    [Fact]
    public async Task PostDelegate_DisposalFromSnapshotSubscriberStopsBatchedNotification()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var provider = new OpenClawChatDataProvider(bridge, post: queued.Enqueue);
        var notifications = new List<ChatProviderNotification>();
        provider.Changed +=
            (_, _) => provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        provider.NotificationRequested +=
            (_, args) => notifications.Add(args.Notification);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "done",
            State = "final",
        });
        AssertSingleQueuedAction(queued)();

        Assert.Empty(notifications);
        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public void DirectDelivery_DisposalFromFirstSubscriberStopsLaterSubscribers()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var provider = new OpenClawChatDataProvider(bridge);
        var laterSubscriberCalls = 0;
        provider.Changed +=
            (_, _) => provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        provider.Changed +=
            (_, _) => Interlocked.Increment(ref laterSubscriberCalls);

        bridge.RaiseStatus(ConnectionStatus.Connecting);

        Assert.Equal(0, Volatile.Read(ref laterSubscriberCalls));
        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_DropsQueuedChangedDeliveryAndFuturePublishes()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var queued = new ConcurrentQueue<Action>();
        var provider = new OpenClawChatDataProvider(bridge, post: queued.Enqueue);
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);

        bridge.RaiseStatus(ConnectionStatus.Connecting);
        var queuedBeforeDispose = AssertSingleQueuedAction(queued);

        await provider.DisposeAsync();
        queuedBeforeDispose();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        Assert.Empty(snapshots);
        Assert.Empty(queued);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightChangedCallback()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var provider = new OpenClawChatDataProvider(bridge);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        provider.Changed += (_, _) =>
        {
            callbackEntered.Set();
            Assert.True(releaseCallback.Wait(TimeSpan.FromSeconds(10)));
        };

        var publishTask = Task.Run(
            () => bridge.RaiseStatus(ConnectionStatus.Connecting));
        Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(10)));
        var disposeTask = Task.Run(async () => await provider.DisposeAsync());
        Assert.True(
            SpinWait.SpinUntil(
                () => provider.PublishDisposedForTests,
                TimeSpan.FromSeconds(10)));
        Assert.False(disposeTask.IsCompleted);
        Assert.False(bridge.IsDisposed);

        releaseCallback.Set();
        await publishTask;
        await disposeTask;

        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_FromChangedCallbackDoesNotDeadlock()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var provider = new OpenClawChatDataProvider(bridge);
        provider.Changed += (_, _) => provider.DisposeAsync().AsTask().GetAwaiter().GetResult();

        await Task.Run(
            () => bridge.RaiseStatus(ConnectionStatus.Connecting))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_ConcurrentExternalAndCallbackDisposalDoesNotDeadlock()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        var provider = new OpenClawChatDataProvider(bridge);
        using var callbackEntered = new ManualResetEventSlim();
        using var allowCallbackDispose = new ManualResetEventSlim();
        provider.Changed += (_, _) =>
        {
            callbackEntered.Set();
            Assert.True(allowCallbackDispose.Wait(TimeSpan.FromSeconds(10)));
            provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        };

        var publishTask = Task.Run(
            () => bridge.RaiseStatus(ConnectionStatus.Connecting));
        Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(10)));
        var externalDispose = Task.Run(async () => await provider.DisposeAsync());
        Assert.True(
            SpinWait.SpinUntil(
                () => provider.PublishDisposedForTests,
                TimeSpan.FromSeconds(10)));

        allowCallbackDispose.Set();
        await publishTask.WaitAsync(TimeSpan.FromSeconds(10));
        await externalDispose.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_PersistsAuthoritativeSnapshotWhenQueuedDeliveryIsDropped()
    {
        using var temp = new TempDirectory();
        var statePath = Path.Combine(temp.DirectoryPath, "last-chat-state.json");
        var queued = new ConcurrentQueue<Action>();
        var (bridge, provider, snapshots, _) = CreateProvider(
            lastChatStatePath: statePath,
            lastChatStateSaveDelay: TimeSpan.FromDays(1),
            post: queued.Enqueue);
        bridge.RaiseSessions(
        [
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Final session",
                Status = "active",
            },
        ]);
        Assert.Single(queued);

        await provider.DisposeAsync();

        Assert.Empty(snapshots);
        var persisted = OpenClawChatDataProvider.LoadLastChatState(statePath);
        Assert.Equal("Final session", persisted?.ThreadTitle);
    }

    [Fact]
    public async Task DisposeAsync_FinalSnapshotWinsOverOlderSelectedStateSave()
    {
        using var temp = new TempDirectory();
        var statePath = Path.Combine(temp.DirectoryPath, "last-chat-state.json");
        using var oldSaveEntered = new ManualResetEventSlim();
        using var releaseOldSave = new ManualResetEventSlim();
        var queued = new ConcurrentQueue<Action>();
        var blockNextSave = 1;
        var (bridge, provider, _, _) = CreateProvider(
            [
                new SessionInfo
                {
                    Key = "old",
                    IsMain = true,
                    DisplayName = "Old session",
                    Status = "active",
                },
            ],
            lastChatStatePath: statePath,
            lastChatStateSaveDelay: TimeSpan.FromDays(1),
            post: queued.Enqueue,
            lastStateSaveReservedForTesting: () =>
            {
                if (Interlocked.Exchange(ref blockNextSave, 0) != 1)
                    return;
                oldSaveEntered.Set();
                Assert.True(releaseOldSave.Wait(TimeSpan.FromSeconds(10)));
            });
        await provider.LoadAsync();

        var oldSave = Task.Factory.StartNew(
            () => provider.RememberSelectedThread("old"),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(oldSaveEntered.Wait(TimeSpan.FromSeconds(10)));
        bridge.RaiseSessions(
        [
            new SessionInfo
            {
                Key = "final",
                IsMain = true,
                DisplayName = "Final session",
                Status = "active",
            },
        ]);
        var dispose = Task.Factory.StartNew(
            () => provider.DisposeAsync().AsTask().GetAwaiter().GetResult(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.False(dispose.IsCompleted);

        releaseOldSave.Set();
        await oldSave;
        await dispose;

        var persisted = OpenClawChatDataProvider.LoadLastChatState(statePath);
        Assert.Equal("Final session", persisted?.ThreadTitle);
    }

    [Fact]
    public async Task DisposeAsync_FinalSnapshotRejectsSelectedStateWaitingOutsidePersistenceFence()
    {
        using var temp = new TempDirectory();
        var statePath = Path.Combine(temp.DirectoryPath, "last-chat-state.json");
        using var staleSaveReady = new ManualResetEventSlim();
        using var releaseStaleSave = new ManualResetEventSlim();
        var (bridge, provider, _, _) = CreateProvider(
            [
                new SessionInfo
                {
                    Key = "old",
                    IsMain = true,
                    DisplayName = "Old session",
                    Status = "active",
                },
            ],
            lastChatStatePath: statePath,
            beforeSelectedStateSaveForTesting: () =>
            {
                staleSaveReady.Set();
                Assert.True(releaseStaleSave.Wait(TimeSpan.FromSeconds(10)));
            });
        await provider.LoadAsync();

        var staleSave = Task.Factory.StartNew(
            () => provider.RememberSelectedThread("old"),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(staleSaveReady.Wait(TimeSpan.FromSeconds(10)));
        bridge.RaiseSessions(
        [
            new SessionInfo
            {
                Key = "final",
                IsMain = true,
                DisplayName = "Final session",
                Status = "active",
            },
        ]);

        await provider.DisposeAsync();
        releaseStaleSave.Set();
        await staleSave;

        var persisted = OpenClawChatDataProvider.LoadLastChatState(statePath);
        Assert.Equal("Final session", persisted?.ThreadTitle);
    }

    [Fact]
    public void ConversationState_DisposalRejectsPersistenceRelevantPresentationMutations()
    {
        var state = new ChatConversationState(
            ConnectionStatus.Connected,
            lastChatState: null,
            seedModels: null);
        var context = new ChatProjectionContext(
            "old",
            HasHandshakeSnapshot: true);
        var before = state.Load(
        [
            new SessionInfo
            {
                Key = "old",
                IsMain = true,
                DisplayName = "Old session",
                Status = "active",
            },
        ],
        context);
        state.DisposeState();

        Assert.Null(state.RememberSelectedThread("new"));
        var sessionsAfterDispose = state.ApplySessions(
        [
            new SessionInfo
            {
                Key = "new",
                IsMain = true,
                DisplayName = "New session",
                Status = "active",
            },
        ],
        new ChatProjectionContext("new", HasHandshakeSnapshot: true));
        var modelsAfterDispose = state.ApplyModels(
            new ModelsListInfo
            {
                Models =
                [
                    new ModelInfo
                    {
                        Id = "new-model",
                        Name = "New model",
                    },
                ],
            },
            context);

        var after = state.Snapshot(context);
        Assert.Equal(
            before.Threads.Select(thread => thread.Id),
            sessionsAfterDispose.Snapshot.Threads.Select(thread => thread.Id));
        Assert.Equal(before.AvailableModels, modelsAfterDispose.AvailableModels);
        Assert.Equal(
            before.Threads.Select(thread => thread.Id),
            after.Threads.Select(thread => thread.Id));
        Assert.Equal(before.AvailableModels, after.AvailableModels);
    }

    [Fact]
    public async Task DisposeAsync_DropsQueuedCommandCatalogDelivery()
    {
        var bridge = new FakeBridge
        {
            Sessions = [MainSession()],
            CurrentStatus = ConnectionStatus.Connected,
            CommandCatalogResult = new CommandCatalog
            {
                IsSupported = true,
                Commands = [new GatewayCommand { Name = "status", NativeName = "/status" }],
            },
        };
        var queued = new ConcurrentQueue<Action>();
        var provider = new OpenClawChatDataProvider(bridge, post: queued.Enqueue);
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);

        await provider.EnsureCommandCatalogAsync();
        var queuedBeforeDispose = AssertSingleQueuedAction(queued);

        await provider.DisposeAsync();
        queuedBeforeDispose();

        Assert.Empty(snapshots);
        Assert.Empty(queued);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForPublishPostInvocation()
    {
        var bridge = new FakeBridge { Sessions = [MainSession()] };
        using var postEntered = new ManualResetEventSlim();
        using var releasePost = new ManualResetEventSlim();
        var queued = new ConcurrentQueue<Action>();
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: callback =>
            {
                postEntered.Set();
                Assert.True(releasePost.Wait(TimeSpan.FromSeconds(10)));
                queued.Enqueue(callback);
            });

        var publishTask = Task.Factory.StartNew(
            () => bridge.RaiseStatus(ConnectionStatus.Connecting),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(postEntered.Wait(TimeSpan.FromSeconds(10)));
        var disposeTask = Task.Run(async () => await provider.DisposeAsync());
        Assert.True(
            SpinWait.SpinUntil(
                () => provider.PublishDisposedForTests,
                TimeSpan.FromSeconds(10)));
        Assert.False(disposeTask.IsCompleted);
        Assert.False(bridge.IsDisposed);

        releasePost.Set();
        await publishTask;
        await disposeTask;

        Assert.True(bridge.IsDisposed);
        AssertSingleQueuedAction(queued)();
    }

    [Fact]
    public async Task DisposeAsync_WaitsForFencedCallbackPostInvocation()
    {
        var bridge = new FakeBridge
        {
            Sessions = [MainSession()],
            CurrentStatus = ConnectionStatus.Connected,
            CommandCatalogResult = new CommandCatalog
            {
                IsSupported = true,
                Commands = [new GatewayCommand { Name = "status", NativeName = "/status" }],
            },
        };
        using var postEntered = new ManualResetEventSlim();
        using var releasePost = new ManualResetEventSlim();
        var queued = new ConcurrentQueue<Action>();
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: callback =>
            {
                postEntered.Set();
                Assert.True(releasePost.Wait(TimeSpan.FromSeconds(10)));
                queued.Enqueue(callback);
            });

        var catalogTask = Task.Factory.StartNew(
                () => provider.EnsureCommandCatalogAsync(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)
            .Unwrap();
        Assert.True(postEntered.Wait(TimeSpan.FromSeconds(10)));
        var disposeTask = Task.Run(async () => await provider.DisposeAsync());
        Assert.True(
            SpinWait.SpinUntil(
                () => provider.PublishDisposedForTests,
                TimeSpan.FromSeconds(10)));
        Assert.False(disposeTask.IsCompleted);
        Assert.False(bridge.IsDisposed);

        releasePost.Set();
        await catalogTask;
        await disposeTask;

        Assert.True(bridge.IsDisposed);
        AssertSingleQueuedAction(queued)();
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightHistoryNotificationCallback()
    {
        var bridge = new FakeBridge
        {
            Sessions = [MainSession()],
            CurrentStatus = ConnectionStatus.Connected,
            HistoryBehavior = _ => Task.FromException<ChatHistoryInfo>(
                new InvalidOperationException("history unavailable")),
        };
        var provider = new OpenClawChatDataProvider(bridge);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        provider.NotificationRequested += (_, _) =>
        {
            callbackEntered.Set();
            Assert.True(releaseCallback.Wait(TimeSpan.FromSeconds(10)));
        };

        var loadTask = Task.Run(() => provider.LoadHistoryAsync("main"));
        Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(10)));
        var disposeTask = Task.Run(async () => await provider.DisposeAsync());
        Assert.True(
            SpinWait.SpinUntil(
                () => provider.PublishDisposedForTests,
                TimeSpan.FromSeconds(10)));
        Assert.False(disposeTask.IsCompleted);

        releaseCallback.Set();
        await loadTask;
        await disposeTask;

        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightCommandCatalogCallback()
    {
        var bridge = new FakeBridge
        {
            Sessions = [MainSession()],
            CurrentStatus = ConnectionStatus.Connected,
            CommandCatalogResult = new CommandCatalog
            {
                IsSupported = true,
                Commands = [new GatewayCommand { Name = "status", NativeName = "/status" }],
            },
        };
        var provider = new OpenClawChatDataProvider(bridge);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        provider.Changed += (_, _) =>
        {
            callbackEntered.Set();
            Assert.True(releaseCallback.Wait(TimeSpan.FromSeconds(10)));
        };

        var catalogTask = Task.Run(() => provider.EnsureCommandCatalogAsync());
        Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(10)));
        var disposeTask = Task.Run(async () => await provider.DisposeAsync());
        Assert.True(
            SpinWait.SpinUntil(
                () => provider.PublishDisposedForTests,
                TimeSpan.FromSeconds(10)));
        Assert.False(disposeTask.IsCompleted);

        releaseCallback.Set();
        await catalogTask;
        await disposeTask;

        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_UnsubscribesAndStopsRaisingChanged()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        await provider.DisposeAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo { SessionKey = "main", Role = "assistant", Text = "after dispose", State = "final" });
        bridge.RaiseSessions(new[] { MainSession() });
        bridge.RaiseStatus(ConnectionStatus.Disconnected);

        Assert.Empty(snapshots);
        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_ConcurrentCalls_DisposesBridgeOnce()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);

        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => provider.DisposeAsync().AsTask()));

        Assert.Equal(1, bridge.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_WithQueuedFollowUp_DoesNotDrainNextMessage()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "b");

        Assert.Equal(new[] { "a" }, bridge.SentMessages);

        await provider.DisposeAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

        Assert.Equal(new[] { "a" }, bridge.SentMessages);
        Assert.True(bridge.IsDisposed);
    }

    [Fact]
    public async Task LoadAsync_FreshInstall_NoSessions_ExposesNotReadyComposeTarget()
    {
        // Replaces the pre-refactor CreateThreadAsync tests: there is no
        // create-thread RPC on the gateway, so the provider must never
        // synthesize a thread out of thin air. Instead, the snapshot exposes
        // a ChatComposeTarget that tells the UI whether/where to send.
        var (_, provider, _, _) = CreateProvider();
        var snap = await provider.LoadAsync();
        Assert.Empty(snap.Threads);
        Assert.False(snap.ComposeTarget.IsReady);
        Assert.Null(snap.ComposeTarget.SessionKey);
    }

    [Fact]
    public async Task LoadAsync_HandshakeKnown_ZeroSessions_ExposesReadyComposeTarget()
    {
        var (bridge, provider, _, _) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        // Real gateways always send sessions.list after handshake (even an
        // empty list). The provider waits for that signal before flipping
        // ComposeTarget.IsReady on — otherwise the UI would briefly render
        // the welcome zero-state for returning users mid-handshake.
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        var snap = await provider.LoadAsync();
        Assert.Empty(snap.Threads);
        Assert.True(snap.ComposeTarget.IsReady);
        Assert.Equal("agent:main:main", snap.ComposeTarget.SessionKey);
        Assert.Equal("main", snap.ComposeTarget.AgentId);
        Assert.Equal("agent:main:main", snap.DefaultThreadId);
    }

    [Fact]
    public async Task CreateQuickChatSession_ZeroSessions_CreatesRootSessionWithoutUnstoredParent()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        var snap = await provider.LoadAsync();
        Assert.True(snap.ComposeTarget.IsReady);

        var key = await provider.CreateQuickChatSessionAsync(snap, CancellationToken.None);

        Assert.Equal("agent:main:new-session", key);
        var request = Assert.Single(bridge.CreateSessionRequests);
        Assert.Null(request.ParentSessionKey);
        Assert.Null(request.AgentId);
        Assert.True(bridge.RequestSessionsCallCount > 0);
    }

    [Fact]
    public async Task CreateQuickChatSession_UnstoredMainWithPendingTimeline_CreatesRootSession()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "agent:main:main",
            Role = "assistant",
            State = "final",
            Text = "pending reply",
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            OpenClawId = "pending-main-message",
        });
        var snap = await provider.LoadAsync();
        Assert.Contains(snap.Threads, t => t.Id == "agent:main:main");

        await provider.CreateQuickChatSessionAsync(snap, CancellationToken.None);

        var request = Assert.Single(bridge.CreateSessionRequests);
        Assert.Null(request.ParentSessionKey);
        Assert.False(request.EmitCommandHooks);
    }

    [Fact]
    public async Task CreateQuickChatSession_StoredComposeSession_KeepsNewCommandParentAndHooks()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([new SessionInfo
        {
            Key = "agent:main:main", IsMain = true, Status = "active", SessionId = "stored-main",
            IsGatewayListed = true,
        }]);
        var snap = await provider.LoadAsync();

        var key = await provider.CreateQuickChatSessionAsync(snap, CancellationToken.None);

        Assert.Equal("agent:main:new-session", key);
        var request = Assert.Single(bridge.CreateSessionRequests);
        Assert.Equal("agent:main:main", request.ParentSessionKey);
        Assert.True(request.EmitCommandHooks);
        Assert.False(request.SucceedsParent);
    }

    [Fact]
    public async Task CreateQuickChatSession_UnknownParentRejection_RetriesOnceAsRootSession()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" }]);
        bridge.CreateSessionResultQueue.Enqueue(new SessionCreateResult
        {
            Ok = false, Error = "INVALID_REQUEST unknown parent session: agent:main:main",
        });
        var snap = await provider.LoadAsync();

        var key = await provider.CreateQuickChatSessionAsync(snap, CancellationToken.None);

        Assert.Equal("agent:main:new-session", key);
        Assert.Collection(bridge.CreateSessionRequests,
            parented => Assert.Equal("agent:main:main", parented.ParentSessionKey),
            root =>
            {
                Assert.Null(root.ParentSessionKey);
                Assert.Null(root.AgentId);
                Assert.False(root.EmitCommandHooks);
            });
        Assert.DoesNotContain(
            (await provider.LoadAsync()).Timelines["agent:main:main"].Entries,
            entry => entry.Text?.Contains("unknown parent", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Theory]
    [InlineData("The gateway did not respond before session creation timed out.", true)]
    [InlineData("The Gateway did not confirm session creation before the request was interrupted.", true)]
    [InlineData("INVALID_REQUEST session limit reached", false)]
    [InlineData("INVALID_REQUEST unknown parent session: agent:main:main", true)]
    public async Task CreateQuickChatSession_OtherParentedFailure_DoesNotRetry(string error, bool uncertain)
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" }]);
        bridge.CreateSessionResultQueue.Enqueue(new SessionCreateResult
        {
            Ok = false, OutcomeUncertain = uncertain, Error = error,
        });
        var snap = await provider.LoadAsync();
        var refreshesBefore = bridge.RequestSessionsCallCount;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.CreateQuickChatSessionAsync(snap, CancellationToken.None));

        Assert.Equal("agent:main:main", Assert.Single(bridge.CreateSessionRequests).ParentSessionKey);
        Assert.Equal(uncertain, bridge.RequestSessionsCallCount > refreshesBefore);
    }

    [Fact]
    public async Task CreateQuickChatSession_RootOutcomeUncertain_RefreshesSessionsAndThrows()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        bridge.CreateSessionResultQueue.Enqueue(new SessionCreateResult
        {
            Ok = false,
            OutcomeUncertain = true,
            Error = "The gateway did not respond before session creation timed out.",
        });
        var snap = await provider.LoadAsync();
        var refreshesBefore = bridge.RequestSessionsCallCount;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.CreateQuickChatSessionAsync(snap, CancellationToken.None));

        Assert.Null(Assert.Single(bridge.CreateSessionRequests).ParentSessionKey);
        Assert.True(bridge.RequestSessionsCallCount > refreshesBefore);
    }

    [Fact]
    public async Task CreateQuickChatSession_LegacyMainAlias_RunsNewFromListedCanonicalMain()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" }]);
        var snap = await provider.LoadAsync();
        Assert.Equal("main", snap.ComposeTarget.SessionKey);

        await provider.CreateQuickChatSessionAsync(snap, CancellationToken.None);

        var request = Assert.Single(bridge.CreateSessionRequests);
        Assert.Equal("agent:main:main", request.ParentSessionKey);
        Assert.True(request.EmitCommandHooks);
    }

    [Fact]
    public async Task CreateQuickChatSession_LegacyMainAlias_DoesNotUseStaleIsMainRowWithDifferentKey()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.DefaultAgentId = "ops";
        bridge.MainSessionKey = "main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" }]);
        var snap = await provider.LoadAsync();
        Assert.Equal("main", snap.ComposeTarget.SessionKey);

        await provider.CreateQuickChatSessionAsync(snap, CancellationToken.None);

        var request = Assert.Single(bridge.CreateSessionRequests);
        Assert.Null(request.ParentSessionKey);
        Assert.False(request.EmitCommandHooks);
    }

    [Fact]
    public async Task QuickChat_CloseAndReopenWhileParentedCreatePending_JoinsTheSameCreate()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" }]);
        var parented = new TaskCompletionSource<SessionCreateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PendingCreateSession = parented;
        var snap = await provider.LoadAsync();
        var sessions = new OpenClawTray.Presentation.DesktopCompanionChatSessions();
        // Mirrors DesktopCompanionChatHost: the window token cancels only the caller's wait.
        Task<string> Open(CancellationToken ct) => sessions.GetOrCreateAsync("gateway",
            () => provider.CreateQuickChatSessionAsync(snap, CancellationToken.None), ct);

        using var closing = new CancellationTokenSource();
        var first = Open(closing.Token);
        closing.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var reopened = Open(default);
        parented.SetResult(new SessionCreateResult
        {
            Ok = false, Error = "INVALID_REQUEST unknown parent session: agent:main:main",
        });

        Assert.Equal("agent:main:new-session", await reopened);
        Assert.Collection(bridge.CreateSessionRequests,
            request => Assert.Equal("agent:main:main", request.ParentSessionKey),
            request => Assert.Null(request.ParentSessionKey));
    }

    [Fact]
    public async Task CreateQuickChatSession_MainTrackedOnlyFromJobEvent_CreatesRootSession()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        // A job or tool event tracks the key client-side before any roster has stored it.
        bridge.RaiseSessions([new SessionInfo
        {
            Key = "agent:main:main", IsMain = true, Status = "active", CurrentActivity = "Job: running",
        }], fromRoster: false);
        var snap = await provider.LoadAsync();
        Assert.True(snap.ComposeTarget.IsReady);

        await provider.CreateQuickChatSessionAsync(snap, CancellationToken.None);

        var request = Assert.Single(bridge.CreateSessionRequests);
        Assert.Null(request.ParentSessionKey);
        Assert.False(request.EmitCommandHooks);
    }

    [Fact]
    public async Task LoadAsync_JobEventAddsUnlistedRowAfterRoster_KeepsComposeReady()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var main = new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" };
        bridge.RaiseSessions([main]);
        bridge.RaiseSessions([main, new SessionInfo { Key = "agent:main:job", Status = "active" }], fromRoster: false);

        Assert.True((await provider.LoadAsync()).ComposeTarget.IsReady);
    }

    [Fact]
    public async Task LoadAsync_ReconnectJobEventWithoutRoster_KeepsQuickChatLocked()
    {
        var (bridge, provider, _, _) = CreateProvider();
        await using var lifetime = provider;
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions([new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" }]);
        Assert.True((await provider.LoadAsync()).ComposeTarget.IsReady);

        bridge.RaiseStatus(ConnectionStatus.Connecting);
        bridge.RaiseStatus(ConnectionStatus.Connected);
        // The client clears listed flags on reconnect; a job event republishes the cached row.
        bridge.RaiseSessions([new SessionInfo
        {
            Key = "agent:main:main", IsMain = true, Status = "active", CurrentActivity = "Job: running",
        }], fromRoster: false);
        Assert.False((await provider.LoadAsync()).ComposeTarget.IsReady);

        bridge.RaiseSessions([new SessionInfo { Key = "agent:main:main", IsMain = true, Status = "active" }]);
        Assert.True((await provider.LoadAsync()).ComposeTarget.IsReady);
    }

    [Fact]
    public async Task LoadAsync_HandshakeComplete_NoSessionKey_SignalsIncompatibleGateway()
    {
        // When the gateway completes the handshake but does not advertise
        // a mainSessionKey (or sessionDefaults.mainKey), the provider must surface
        // an "Incompatible gateway" connection label and a NotReady compose target
        // so the UI can show a clear "gateway update required" message rather than
        // silently blocking send. Relates to issue #459.
        var (bridge, provider, _, _) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = null;   // incompatible gateway: no session key
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var snap = await provider.LoadAsync();

        Assert.Equal("Incompatible gateway", snap.ConnectionStatus);
        Assert.False(snap.ComposeTarget.IsReady);
        Assert.Null(snap.ComposeTarget.SessionKey);
    }

    [Fact]
    public async Task StatusChanged_IncompatibleGateway_IsReflectedInSnapshotConnectionLabel()
    {
        // Raise Connected with handshake present but no session key; the snapshot
        // must use "Incompatible gateway" rather than the plain "Connected" label.
        var (bridge, provider, snapshots, _) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = null;
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseStatus(ConnectionStatus.Connected);

        Assert.NotEmpty(snapshots);
        Assert.Equal("Incompatible gateway", snapshots[^1].ConnectionStatus);
        Assert.False(snapshots[^1].ComposeTarget.IsReady);
    }

    [Fact]
    public async Task LoadAsync_HandshakeKnownButSessionsNotYetReceived_ComposeTargetNotReady()
    {
        // Regression: in the brief window between hello-ok (HasHandshakeSnapshot
        // becomes true) and the first sessions.list, the provider used to expose
        // a ready ComposeTarget. The chat root would then synthesize a
        // compose-only thread and render the welcome zero-state — even for a
        // returning user whose real sessions were about to be delivered. The
        // sessions-list-received gate keeps ComposeTarget.IsReady=false until
        // the gateway has confirmed the session list for this connection.
        var (bridge, provider, _, _) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        // No RaiseSessions yet — simulate the mid-handshake window.
        var snap = await provider.LoadAsync();
        Assert.Empty(snap.Threads);
        Assert.False(snap.ComposeTarget.IsReady);
    }

    [Fact]
    public async Task StatusDisconnected_AfterSessionsReceived_ComposeTargetResetsToNotReady()
    {
        // The sessions-list-received gate must reset on disconnect — otherwise
        // a reconnect would keep ComposeTarget ready against a stale session
        // list from the previous connection.
        var (bridge, provider, _, _) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        Assert.True((await provider.LoadAsync()).ComposeTarget.IsReady);

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        var snap = await provider.LoadAsync();
        Assert.False(snap.ComposeTarget.IsReady);
    }

    // ── Parity additions: streaming, lifecycle, reasoning, history, abort ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveReply_RendersChatFramesAndIgnoresAgentAssistantText(bool chatAhead)
    {
        // Gateways without chat-only-assistant-text also send the reply as phased agent deltas.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        ChatMessageInfo Chat(string text, string state)
        {
            var payload = JsonDocument.Parse($$"""{"sessionKey":"main","runId":"r1","state":"{{state}}"}""").RootElement;
            var message = JsonSerializer.SerializeToElement(
                new { role = "assistant", content = new[] { new { type = "text", text } } });
            return new ChatMessageInfo
            {
                SessionKey = "main", RunId = "r1", Role = "assistant", Text = text, State = state,
                Presentation = OpenClawGatewayClient.ReadChatPresentation(message, payload),
            };
        }
        AgentEventInfo Agent(string delta, string text) => MakeAgentEvent("assistant",
            JsonSerializer.Serialize(new { itemId = "i1", delta, text, phase = "final_answer" }), runId: "r1");
        string Reply() => Assert.Single(snapshots[^1].Timelines["main"].Entries).Text;

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r1"));
        bridge.RaiseAgent(Agent("Yep", "Yep"));
        Assert.Empty(snapshots[^1].Timelines["main"].Entries);
        bridge.RaiseChat(Chat(chatAhead ? "Yep—Tony" : "Yep", "delta"));
        Assert.Equal(chatAhead ? "Yep—Tony" : "Yep", Reply());
        bridge.RaiseAgent(Agent("—Tony here.", "Yep—Tony here."));
        Assert.Equal(chatAhead ? "Yep—Tony" : "Yep", Reply());
        bridge.RaiseChat(Chat("Yep—Tony here.", "delta"));
        Assert.Equal("Yep—Tony here.", Reply());

        bridge.RaiseChat(Chat("Yep—Tony here.", "final"));
        var reply = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("Yep—Tony here.", reply.Text);
        Assert.False(reply.IsStreaming);
    }

    [Theory]
    [InlineData("""{"type":"text","text":"Yep—Tony here.","textSignature":"{\"v\":1,\"id\":\"msg_1\",\"phase\":\"final_answer\"}"}""", null, false)]
    [InlineData("""{"type":"text","text":"Yep—Tony here.","textSignature":"{\"v\":1,\"id\":\"msg_1\",\"phase\":\"final_answer\"}"}""", null, true)]
    [InlineData("""{"type":"text","text":"Yep—Tony here."}""", "final_answer", false)]
    [InlineData("""{"type":"text","text":"Yep—Tony here."}""", "final_answer", true)]
    public async Task LiveReply_UnphasedChatDeltasThenResponsesFinalRenderOneBubble(
        string block, string? messagePhase, bool lifecycleEndBeforeFinal)
    {
        // Responses-API finals carry final_answer on the persisted message; live chat deltas never do.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r1"));
        bridge.RaiseChat(AssistantDelta("Yep", "r1"));
        bridge.RaiseChat(AssistantDelta("Yep—Tony here.", "r1"));
        if (lifecycleEndBeforeFinal)
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "r1"));
        var phaseProperty = messagePhase is null ? "" : $"\"phase\":\"{messagePhase}\",";
        using var json = JsonDocument.Parse(
            "{\"messages\":[{\"role\":\"assistant\"," + phaseProperty +
            "\"__openclaw\":{\"runId\":\"r1\"},\"content\":[" + block + "]}]}");
        var final = Assert.Single(ParseHistoryPayload(json.RootElement).Messages);
        final.State = "final";
        bridge.RaiseChat(final);

        var timeline = snapshots[^1].Timelines["main"];
        var reply = Assert.Single(timeline.Entries);
        Assert.Equal("Yep—Tony here.", reply.Text);
        Assert.False(reply.IsStreaming);
        Assert.False(timeline.TurnActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveReply_PersistedFinalAnswerRowFinishesStreamingBubble(bool clearAfterRow)
    {
        // Gateway 2026.11.1 saves the reply row before its unsigned chat final, then clears the
        // live preview unless the held final supersedes that clear.
        using var identity = new OpenClaw.TestSupport.TempDirectory();
        using var client = new OpenClawGatewayClient("ws://127.0.0.1:1", "test-token", identityPath: identity.Path);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        client.ChatMessageReceived += (_, message) => bridge.RaiseChat(message);
        var processMessage = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        void Frame(string eventName, object payload) =>
            processMessage.Invoke(client, [JsonSerializer.Serialize(new { type = "event", @event = eventName, payload })]);
        object Text(string text) => new { type = "text", text };
        const string reply = "Test received. 👋";

        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r1"));
        Frame("chat", new { runId = "r1", sessionKey = "main", seq = 1, state = "delta", deltaText = "Test",
            message = new { role = "assistant", content = new[] { Text("Test") }, timestamp = 1 } });
        Frame("chat", new { runId = "r1", sessionKey = "main", seq = 2, state = "delta", deltaText = " received. 👋",
            message = new { role = "assistant", content = new[] { Text(reply) }, timestamp = 2 } });
        Frame("session.message", new
        {
            sessionKey = "main", runId = "r1", hasActiveRun = true, activeRunIds = new[] { "r1" },
            messageId = "m2", messageSeq = 2,
            message = new
            {
                role = "assistant", timestamp = 3, __openclaw = new { id = "m2", seq = 2, runId = "r1" },
                content = new object[]
                {
                    new { type = "text", text = reply,
                        textSignature = """{"v":1,"id":"msg_1","phase":"final_answer"}""" },
                },
            },
        });
        if (clearAfterRow)
            Frame("chat", new { runId = "r1", sessionKey = "main", seq = 3, state = "delta", replace = true,
                deltaText = "", message = new { role = "assistant", content = new[] { Text("") }, timestamp = 4 } });
        var saved = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(reply, saved.Text);
        Assert.Equal("m2", saved.Presentation?.MessageId);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "r1"));
        Frame("chat", new { runId = "r1", sessionKey = "main", seq = clearAfterRow ? 4 : 3, state = "final",
            message = new { role = "assistant", content = new[] { Text(reply) }, timestamp = 5,
                __openclaw = new { runId = "r1", idempotencyKey = "r1:assistant" } } });

        var timeline = snapshots[^1].Timelines["main"];
        var bubble = Assert.Single(timeline.Entries);
        Assert.Equal(reply, bubble.Text);
        Assert.False(bubble.IsStreaming);
        Assert.False(timeline.TurnActive);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public async Task LiveReply_EmptyReplacementRetiresOnlyUnpersistedPreview(
        bool clearBeforeRow, bool previewMatchesSavedText, bool endBeforeClear)
    {
        // Gateway 2026.11.1 clears the live preview when it saves the assistant row: after the row
        // while that row is still publishing, otherwise before it.
        using var identity = new OpenClaw.TestSupport.TempDirectory();
        using var client = new OpenClawGatewayClient("ws://127.0.0.1:1", "test-token", identityPath: identity.Path);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        client.ChatMessageReceived += (_, message) => bridge.RaiseChat(message);
        var processMessage = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        void Frame(string eventName, object payload) =>
            processMessage.Invoke(client, [JsonSerializer.Serialize(new { type = "event", @event = eventName, payload })]);
        object Text(string text) => new { type = "text", text };
        void End() => bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "r1"));
        void Clear() => Frame("chat", new { runId = "r1", sessionKey = "main", seq = 2, state = "delta", replace = true,
            deltaText = "", message = new { role = "assistant", content = new[] { Text("") }, timestamp = 2 } });
        const string reply = "Three demos completed successfully.";
        var preview = previewMatchesSavedText ? reply : "Three dem";

        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r1"));
        Frame("chat", new { runId = "r1", sessionKey = "main", seq = 1, state = "delta", deltaText = preview,
            message = new { role = "assistant", content = new[] { Text(preview) }, timestamp = 1 } });
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"sessions_yield","toolCallId":"yield-1"}""", runId: "r1"));
        if (clearBeforeRow)
            Clear();
        Frame("session.message", new
        {
            sessionKey = "main", runId = "r1", hasActiveRun = true, activeRunIds = new[] { "r1" },
            messageId = "m1", messageSeq = 3,
            message = new
            {
                role = "assistant", timestamp = 3, stopReason = "toolUse",
                __openclaw = new { id = "m1", seq = 3, runId = "r1" },
                content = new object[]
                {
                    Text(reply),
                    new { type = "toolCall", id = "yield-1", name = "sessions_yield", arguments = new { } },
                },
            },
        });
        if (endBeforeClear)
            End();
        if (!clearBeforeRow)
            Clear();
        var saved = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal(reply, saved.Text);
        Assert.Equal("m1", saved.Presentation?.MessageId);
        if (!endBeforeClear)
            End();
        Frame("chat", new { runId = "r1", sessionKey = "main", seq = 3, state = "final",
            message = new { role = "assistant", content = new[] { Text(reply) }, timestamp = 4,
                __openclaw = new { runId = "r1", idempotencyKey = "r1:assistant" } } });

        var entries = snapshots[^1].Timelines["main"].Entries;
        var assistant = Assert.Single(entries, entry => entry.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal(reply, assistant.Text);
        Assert.False(assistant.IsStreaming);
        Assert.Single(entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall);
    }

    [Fact]
    public async Task AgentEvent_AssistantContent_IsIgnoredBecauseChatMessageCarriesFinalText()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("assistant",
            """{"content":"Final answer."}"""));

        Assert.Empty(snapshots);
    }

    [Fact]
    public async Task AgentEvent_LifecycleStart_SetsTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle",
            """{"phase":"start"}""", runId: "run-1"));

        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
    }

    [Fact]
    public async Task AgentEvent_LifecycleEnd_ClearsTurnActiveAndAssistant()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(AssistantDelta("hi", "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

        var snap = await provider.LoadAsync();
        var timeline = snap.Timelines["main"];
        Assert.False(timeline.TurnActive);
        Assert.Null(timeline.ActiveAssistantId);
    }

    [Fact]
    public async Task AssistantStreamThenFinal_RecordsExactThroughputSample()
    {
        var clock = new OpenClaw.TestSupport.ManualTimeProvider();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() }, throughputTimeProvider: clock);
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(AssistantDelta("Hello", "run-1"));
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.RaiseChat(AssistantDelta("Hello world", "run-1"));
        // Cumulative chat frames count only their growth: 11 characters over 1 s.
        Assert.Equal(11d / ChatThroughputTracker.CharactersPerToken, provider.GetThroughput("main").LiveTokensPerSecond);
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Hello world",
            State = "final",
            OutputTokens = 100,
        });

        var stats = provider.GetThroughput("main");
        Assert.Equal(1, stats.SampleCount);
        Assert.Equal(50d, stats.LatestTokensPerSecond);
    }

    [Fact]
    public async Task ThinkingThenUsageThenBurstReply_RecordsPerCallThroughputAndNotifies()
    {
        // Gateway order observed live: thinking deltas stream, the usage event closes the model
        // call with the run-cumulative output tokens, then the reply text arrives in one burst.
        var clock = new OpenClaw.TestSupport.ManualTimeProvider();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() }, throughputTimeProvider: clock);
        await provider.LoadAsync();
        var changed = new List<string>();
        provider.ThroughputChanged += changed.Add;

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"Let me","delta":"Let me"}""", runId: "run-1"));
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"Let me think","delta":" think"}""", runId: "run-1"));
        Assert.NotNull(provider.GetThroughput("main").LiveTokensPerSecond);
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":100}""", runId: "run-1"));
        bridge.RaiseChat(AssistantDelta("Hello world", "run-1"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Hello world",
            State = "final",
            OutputTokens = 100,
        });

        var stats = provider.GetThroughput("main");
        Assert.Equal(1, stats.SampleCount);
        Assert.Equal(50d, stats.LatestTokensPerSecond);
        Assert.Contains("main", changed);
    }

    [Fact]
    public async Task UsageForRunStartedBeforeProvider_RecordsNoOutlierSample()
    {
        var clock = new OpenClaw.TestSupport.ManualTimeProvider();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() }, throughputTimeProvider: clock);
        await provider.LoadAsync();

        // No lifecycle start observed: the run-cumulative total covers calls this provider never timed.
        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"x","delta":"x"}""", runId: "run-1"));
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":5000}""", runId: "run-1"));

        Assert.Equal(0, provider.GetThroughput("main").SampleCount);

        // The adopted baseline makes the next call in the same run measurable.
        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"xy","delta":"y"}""", runId: "run-1"));
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":5060}""", runId: "run-1"));
        Assert.Equal(60d, provider.GetThroughput("main").LatestTokensPerSecond);
    }

    [Fact]
    public async Task BufferedLifecycleStartAfterReset_ResetsThroughputBaseline()
    {
        // sessions.reset can buffer lifecycle start until chat.send is accepted. That open
        // must start a new throughput run; otherwise the next usage total is subtracted from
        // the previous run (150 - 100 over 2s = 25 tps instead of 75).
        var sendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new OpenClaw.TestSupport.ManualTimeProvider();
        var (bridge, provider, _, _) = CreateProvider(
            new[] { MainSession() },
            throughputTimeProvider: clock);
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"x","delta":"x"}""", runId: "run-1"));
        clock.Advance(TimeSpan.FromSeconds(2));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":100}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        Assert.Equal(50d, provider.GetThroughput("main").LatestTokensPerSecond);

        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main"
        });

        var sendTask = provider.SendMessageAsync("main", "after reset");
        var earlyStart = MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run");
        earlyStart.Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        bridge.RaiseAgent(earlyStart);
        Assert.Equal(50d, provider.GetThroughput("main").LatestTokensPerSecond);

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "new-run" });
        sendGate.SetResult();
        await sendTask;

        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"y","delta":"y"}""", runId: "new-run"));
        clock.Advance(TimeSpan.FromSeconds(2));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":150}""", runId: "new-run"));

        var stats = provider.GetThroughput("main");
        Assert.Equal(2, stats.SampleCount);
        Assert.Equal(75d, stats.LatestTokensPerSecond);
    }

    [Fact]
    public async Task ReconnectDuringRunWithMissedStart_DoesNotSubtractPreDisconnectBaseline()
    {
        // Run A reports 100 tokens, the connection drops before its terminal event, and the app
        // reconnects after run B started. B's first usage total (5000) spans calls this provider never
        // timed, so it must only become the baseline, not (5000 - 100) / 2 = 2450 tps.
        var clock = new OpenClaw.TestSupport.ManualTimeProvider();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() }, throughputTimeProvider: clock);
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"x","delta":"x"}""", runId: "run-a"));
        clock.Advance(TimeSpan.FromSeconds(2));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":100}""", runId: "run-a"));
        Assert.Equal(50d, provider.GetThroughput("main").LatestTokensPerSecond);

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);

        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"y","delta":"y"}""", runId: "run-b"));
        clock.Advance(TimeSpan.FromSeconds(2));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":5000}""", runId: "run-b"));

        var afterReconnect = provider.GetThroughput("main");
        Assert.Equal(1, afterReconnect.SampleCount);
        Assert.Equal(50d, afterReconnect.LatestTokensPerSecond);

        // The adopted baseline makes the next call of run B measurable.
        bridge.RaiseAgent(MakeAgentEvent("thinking", """{"text":"yz","delta":"z"}""", runId: "run-b"));
        clock.Advance(TimeSpan.FromSeconds(1));
        bridge.RaiseAgent(MakeAgentEvent("usage", """{"outputTokens":5060}""", runId: "run-b"));

        var stats = provider.GetThroughput("main");
        Assert.Equal(2, stats.SampleCount);
        Assert.Equal(60d, stats.LatestTokensPerSecond);
    }

    [Fact]
    public async Task AgentEvent_LifecycleError_AppendsErrorStatusEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        var evt = MakeAgentEvent("lifecycle", """{"phase":"error","error":"model unreachable"}""", runId: "run-1");
        bridge.RaiseAgent(evt);

        var timeline = snapshots[^1].Timelines["main"];
        Assert.False(timeline.TurnActive);
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status && e.Text.Contains("model unreachable"));
    }

    [Fact]
    public async Task AgentEvent_LifecycleError_DispatchesNextQueuedMessage()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"error","message":"model unreachable"}""", runId: "run-1"));

        await WaitForConditionAsync(() =>
            bridge.SentMessages.Count >= 2 &&
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Any(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "second"));

        Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
    }

    [Fact]
    public async Task AssistantFinal_DispatchesNextQueuedMessageWithoutLifecycleEnd()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() =>
            bridge.SentMessages.Count >= 2 &&
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Any(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "second"));

        Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
    }

    [Fact]
    public async Task QueuedDuplicateUserMessages_AcceptedAckPromotesEachPromptByIdentity()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-4", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "Hello");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "Hello");
        await provider.SendMessageAsync("main", "Hello");
        await provider.SendMessageAsync("main", "Hello");

        Assert.Equal(new[] { "Hello" }, bridge.SentMessages);
        Assert.Equal(3, GetQueuedMessages(snapshots[^1], "main").Count);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "reply 1",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() =>
            GetQueuedMessages(snapshots[^1], "main").Count == 2 &&
            snapshots[^1].Timelines["main"].Entries.Count(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "Hello") == 2);

        Assert.Equal(2, bridge.SentMessages.Count);
        Assert.Equal(2, GetQueuedMessages(snapshots[^1], "main").Count);
        Assert.Equal(2, snapshots[^1].Timelines["main"].Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "Hello"));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "reply 2",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 3; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() =>
            GetQueuedMessages(snapshots[^1], "main").Count == 1 &&
            snapshots[^1].Timelines["main"].Entries.Count(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "Hello") == 3);

        Assert.Equal(3, bridge.SentMessages.Count);
        Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(3, snapshots[^1].Timelines["main"].Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "Hello"));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "reply 3",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 4; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() =>
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Count(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "Hello") == 4);

        Assert.Equal(new[] { "Hello", "Hello", "Hello", "Hello" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.All(bridge.SentIdempotencyKeys, key => Assert.False(string.IsNullOrWhiteSpace(key)));
        Assert.Equal(4, bridge.SentIdempotencyKeys.Distinct(StringComparer.Ordinal).Count());

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "reply 4",
            State = "final",
        });

        Assert.Equal(
            new[] { "Hello", "reply 1", "Hello", "reply 2", "Hello", "reply 3", "Hello", "reply 4" },
            snapshots[^1].Timelines["main"].Entries
                .Where(e => e.Kind is ChatTimelineItemKind.User or ChatTimelineItemKind.Assistant)
                .Select(e => e.Text)
                .ToArray());
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_RemovesOneDuplicateQueuedItemAndPreventsDispatch()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-next-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-next-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "active");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-active"));
        await provider.SendMessageAsync("main", "same");
        await provider.SendMessageAsync("main", "same");
        await provider.SendMessageAsync("main", "same");

        var queuedBeforeCancel = GetQueuedMessages(snapshots[^1], "main");
        Assert.Equal(3, queuedBeforeCancel.Count);
        Assert.All(queuedBeforeCancel, message => Assert.Equal("same", message.Text));
        var canceledId = queuedBeforeCancel[1].Id;

        var canceled = await provider.CancelQueuedMessageAsync("main", canceledId);

        var queuedAfterCancel = GetQueuedMessages(snapshots[^1], "main");
        Assert.True(canceled);
        Assert.Equal(2, queuedAfterCancel.Count);
        Assert.DoesNotContain(queuedAfterCancel, message => message.Id == canceledId);
        Assert.All(queuedAfterCancel, message => Assert.Equal("same", message.Text));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "active response",
            State = "final",
        });
        await WaitForConditionAsync(() =>
            bridge.SentMessages.Count >= 2 &&
            GetQueuedMessages(snapshots[^1], "main").Count == 1);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "response 1",
            State = "final",
        });
        await WaitForConditionAsync(() =>
            bridge.SentMessages.Count >= 3 &&
            GetQueuedMessages(snapshots[^1], "main").Count == 0);

        Assert.Equal(new[] { "active", "same", "same" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(2, snapshots[^1].Timelines["main"].Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "same"));
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_RemovesFailedQueuedCard()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "failed", Error = "gateway rejected queued send" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "active");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-active"));
        await provider.SendMessageAsync("main", "failed queued");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "active response",
            State = "final",
        });
        await WaitForConditionAsync(() => HasFailedQueuedMessage(snapshots[^1], "main", "failed queued"));

        var failed = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(ChatQueuedMessageSendState.Failed, failed.SendState);

        var canceled = await provider.CancelQueuedMessageAsync("main", failed.Id);

        Assert.True(canceled);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.False(snapshots[^1].QueuedMessagesByThread?.ContainsKey("main") == true);
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_RemovingLastQueuedMessageClearsStaleDrainGuard()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "active");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-active"));
        await provider.SendMessageAsync("main", "queued");

        var queued = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        var scheduled = GetQueuedDrainScheduledThreads(provider);
        scheduled.Add("main");

        var canceled = await provider.CancelQueuedMessageAsync("main", queued.Id);

        Assert.True(canceled);
        Assert.DoesNotContain("main", scheduled);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_ReturnsFalseForSendingQueuedCard()
    {
        var queuedSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQueuedSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-queued", Status = "started" });
        bridge.SendBehavior = async (message, _, _) =>
        {
            if (message == "queued")
            {
                queuedSendStarted.SetResult();
                await releaseQueuedSend.Task;
            }
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "active");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-active"));
        await provider.SendMessageAsync("main", "queued");
        var queued = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "active response",
            State = "final",
        });
        await queuedSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForConditionAsync(() =>
            GetQueuedMessages(snapshots[^1], "main").Single().SendState == ChatQueuedMessageSendState.Sending);

        var canceled = await provider.CancelQueuedMessageAsync("main", queued.Id);

        Assert.False(canceled);
        Assert.Equal(ChatQueuedMessageSendState.Sending, GetQueuedMessages(snapshots[^1], "main").Single().SendState);
        releaseQueuedSend.SetResult();
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_DoesNotTurnActiveLocalRunIntoRemoteRun()
    {
        var historyCalls = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        bridge.HistoryBehavior = _ =>
        {
            historyCalls++;
            return Task.FromResult(new ChatHistoryInfo { SessionKey = "main" });
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "active");
        await provider.SendMessageAsync("main", "queued");

        var queued = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        await provider.CancelQueuedMessageAsync("main", queued.Id);

        historyCalls = 0;
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-active"));
        await Task.Delay(50);

        Assert.Equal(0, historyCalls);
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_LastQueuedAfterLifecycleEndAllowsNextRemoteRunBackfill()
    {
        var historyCalls = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-active", Status = "started" });
        bridge.HistoryBehavior = _ =>
        {
            historyCalls++;
            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = new[]
                {
                    new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "remote prompt" },
                },
            });
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "active");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-active"));
        await provider.SendMessageAsync("main", "queued");
        var queued = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-active"));
        var canceled = await provider.CancelQueuedMessageAsync("main", queued.Id);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-remote"));

        Assert.True(canceled);
        await WaitForConditionAsync(() =>
            historyCalls > 0 &&
            snapshots[^1].Timelines["main"].Entries.Any(entry =>
                entry.Kind == ChatTimelineItemKind.User && entry.Text == "remote prompt"));
        Assert.True(historyCalls > 0);
        Assert.Contains(snapshots[^1].Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.User && entry.Text == "remote prompt");
        Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.User && entry.Text == "queued");
    }

    [Fact]
    public async Task QueuedSend_LifecycleStartBeforeAck_PromotesByIdempotencyKey()
    {
        var secondSendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "started" });
        bridge.SendBehavior = (_, _, _) =>
        {
            sendCount++;
            if (sendCount == 2)
            {
                var preAckRunId = Assert.Single(bridge.SentIdempotencyKeys.Skip(1));
                Assert.False(string.IsNullOrWhiteSpace(preAckRunId));
                bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: preAckRunId));
                return secondSendGate.Task;
            }

            return Task.CompletedTask;
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() =>
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Any(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "second"));

        Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");

        secondSendGate.SetResult();
    }

    private static readonly TimeSpan QueuedSendProbeDeadline = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task QueuedSend_InFlightAckWithoutLifecycle_RequeuesAndRetriesSameIdempotencyKey()
    {
        var drains = new ControlledQueueDrains();
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requeued = new TaskCompletionSource<(ChatDataSnapshot Snapshot, int SendCount, string? Key)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource<ChatDataSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var phase = "setup";
        using var activities = new ChatActivityCollector();
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() }, queueDrainScheduler: drains.Schedule);
        await using var providerLifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "in_flight" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendBehavior = (_, _, _) =>
        {
            switch (Interlocked.Increment(ref sendCount))
            {
                case 2:
                    secondEntered.TrySetResult();
                    return releaseSecond.Task;
                case 3:
                    retryEntered.TrySetResult();
                    return releaseRetry.Task;
                default:
                    return Task.CompletedTask;
            }
        };
        // Own both gates from the first operation after installing the bridge behavior.
        await RunQueuedSendProbeAsync(async () =>
        {
            provider.Changed += (_, e) =>
            {
                var queued = GetQueuedMessages(e.Snapshot, "main");
                if (Volatile.Read(ref sendCount) >= 2 &&
                    queued.Count == 1 && queued[0].Text == "Hello" &&
                    queued[0].SendState == ChatQueuedMessageSendState.Queued &&
                    e.Snapshot.Timelines["main"].Entries.All(item =>
                        item.Kind != ChatTimelineItemKind.User || item.Text != "Hello"))
                {
                    // Count/key belong to this actual publication, not a later test continuation.
                    requeued.TrySetResult((e.Snapshot, bridge.SentMessages.Count, bridge.SentIdempotencyKeys[1]));
                }
                if (queued.Count == 0 &&
                    e.Snapshot.Timelines.TryGetValue("main", out var timeline) &&
                    timeline.Entries.Any(item => item.Kind == ChatTimelineItemKind.User && item.Text == "Hello"))
                    committed.TrySetResult(e.Snapshot);
            };
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.SendMessageAsync("main", "first");
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
            await provider.SendMessageAsync("main", "Hello");

            phase = "nonterminal-negative-control";
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "assistant", Text = "first response", State = "delta",
            });
            Assert.Equal(0, drains.ScheduledCount);
            Assert.Single(bridge.SentMessages);
            Assert.Equal(ChatQueuedMessageSendState.Queued,
                Assert.Single(GetQueuedMessages(snapshots[^1], "main")).SendState);

            phase = "terminal-scheduling";
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "assistant", Text = "first response", State = "final",
            });
            // No sessions update or private dispatch call may repair missing terminal scheduling.
            Assert.Equal(1, drains.ScheduledCount);
            Assert.Single(bridge.SentMessages);
            var firstDrain = drains.RunNextAsync();
            phase = "second-send-admission-held";
            await secondEntered.Task.WaitAsync(QueuedSendProbeDeadline);
            Assert.False(firstDrain.IsCompleted);
            Assert.False(requeued.Task.IsCompleted);
            Assert.False(committed.Task.IsCompleted);
            Assert.Equal(2, bridge.SentMessages.Count);
            var firstAttemptKey = bridge.SentIdempotencyKeys[1];
            Assert.False(string.IsNullOrWhiteSpace(firstAttemptKey));
            var awaitingAdmission = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
            Assert.Equal("Hello", awaitingAdmission.Text);
            Assert.Equal(ChatQueuedMessageSendState.Sending, awaitingAdmission.SendState);
            Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, item =>
                item.Kind == ChatTimelineItemKind.User && item.Text == "Hello");

            phase = "in-flight-requeue";
            releaseSecond.TrySetResult();
            await firstDrain.WaitAsync(QueuedSendProbeDeadline);
            var boundary = await requeued.Task.WaitAsync(QueuedSendProbeDeadline);
            Assert.Equal(2, boundary.SendCount);
            Assert.Equal(firstAttemptKey, boundary.Key);
            var deferred = Assert.Single(GetQueuedMessages(boundary.Snapshot, "main"));
            Assert.Equal("Hello", deferred.Text);
            Assert.Equal(ChatQueuedMessageSendState.Queued, deferred.SendState);
            Assert.DoesNotContain(boundary.Snapshot.Timelines["main"].Entries, item =>
                item.Kind == ChatTimelineItemKind.User && item.Text == "Hello");

            phase = "retry-admission-wait";
            Assert.Equal(2, drains.ScheduledCount);
            var retryDrain = await drains.RunUntilAdmissionAsync(retryEntered.Task, QueuedSendProbeDeadline);
            phase = "retry-admission-held";
            Assert.False(retryDrain.IsCompleted);
            Assert.False(drains.HasPending);
            var callbacksAtAdmission = drains.OwnedCompletions;
            Assert.Same(retryDrain, Assert.Single(callbacksAtAdmission, task => !task.IsCompleted));
            Assert.All(callbacksAtAdmission.Where(task => !ReferenceEquals(task, retryDrain)),
                task => Assert.True(task.IsCompletedSuccessfully));
            Assert.Equal(3, bridge.SentMessages.Count);
            Assert.Equal(firstAttemptKey, bridge.SentIdempotencyKeys[2]);
            var sending = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
            Assert.Equal("Hello", sending.Text);
            Assert.Equal(ChatQueuedMessageSendState.Sending, sending.SendState);
            Assert.False(committed.Task.IsCompleted);
            Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, item =>
                item.Kind == ChatTimelineItemKind.User && item.Text == "Hello");

            phase = "accepted-retry";
            releaseRetry.TrySetResult();
            await retryDrain.WaitAsync(QueuedSendProbeDeadline);
            var committedSnapshot = await committed.Task.WaitAsync(QueuedSendProbeDeadline);
            Assert.Equal(3, bridge.SentMessages.Count);
            Assert.Equal(firstAttemptKey, bridge.SentIdempotencyKeys[2]);
            Assert.Empty(GetQueuedMessages(committedSnapshot, "main"));
            Assert.Single(committedSnapshot.Timelines["main"].Entries, item =>
                item.Kind == ChatTimelineItemKind.User && item.Text == "Hello");
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-2"));
            var admissionStatuses = activities.Stopped
                .Where(activity => activity.OperationName == ChatTelemetryTracker.SendSpanName)
                .Select(activity => activity.GetTagItem(ChatTelemetryTracker.AdmissionStatusTag)).ToArray();
            Assert.Equal(new object?[] { "accepted", "deferred", "accepted" }, admissionStatuses);
            Assert.False(drains.HasPending);
            Assert.All(drains.OwnedCompletions, task => Assert.True(task.IsCompletedSuccessfully));
            phase = "complete";
        }, async () =>
        {
            releaseSecond.TrySetResult();
            releaseRetry.TrySetResult();
            await drains.DrainAsync(QueuedSendProbeDeadline);
        }, cleanupType => output.WriteLine(
            $"phase={phase} sendCount={Volatile.Read(ref sendCount)} scheduledDrains={drains.ScheduledCount} cleanupExceptionType={cleanupType ?? "none"}"));
    }

    [Fact]
    public async Task QueuedSend_NotSentRetryAfterInFlight_RemainsUnknownAndPreservesCurrentTurn()
    {
        var drains = new ControlledQueueDrains();
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { MainSession() }, queueDrainScheduler: drains.Schedule);
        await using var providerLifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "in_flight" });
        bridge.SendBehavior = async (_, _, _) =>
        {
            switch (Interlocked.Increment(ref sendCount))
            {
                case 2:
                    secondEntered.TrySetResult();
                    await releaseSecond.Task;
                    break;
                case 3:
                    retryEntered.TrySetResult();
                    await releaseRetry.Task;
                    throw new GatewayRequestNotSentException(
                        "Gateway connection changed before chat.send could be sent.");
            }
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "Hello");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });

        var firstDrain = drains.RunNextAsync();
        await secondEntered.Task.WaitAsync(QueuedSendProbeDeadline);
        releaseSecond.TrySetResult();
        await firstDrain.WaitAsync(QueuedSendProbeDeadline);
        var requeued = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(ChatQueuedMessageSendState.Queued, requeued.SendState);

        var retryDrain = await drains.RunUntilAdmissionAsync(
            retryEntered.Task,
            QueuedSendProbeDeadline);
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-current-run"));
        releaseRetry.TrySetResult();
        await retryDrain.WaitAsync(QueuedSendProbeDeadline);

        var failedRetry = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(ChatQueuedMessageSendState.Failed, failedRetry.SendState);
        Assert.Equal(ChatQueueState.SendOutcomeUnknownError, failedRetry.ErrorText);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Equal(3, bridge.SentMessages.Count);
        Assert.Equal(bridge.SentIdempotencyKeys[1], bridge.SentIdempotencyKeys[2]);
    }

    [Fact]
    public async Task QueuedSend_RetryDriver_FollowsCapturedRearmAndReturnsHeldAdmission()
    {
        var drains = new ControlledQueueDrains();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stages = new List<string>();
        Task? admissionCallback = null;
        var rearmCallback = drains.Schedule(() =>
        {
            stages.Add("rearm");
            admissionCallback = drains.Schedule(() =>
            {
                stages.Add("admit");
                entered.TrySetResult();
                return release.Task;
            });
            return Task.CompletedTask;
        });
        await RunQueuedSendProbeAsync(async () =>
        {
            var held = await drains.RunUntilAdmissionAsync(entered.Task, QueuedSendProbeDeadline);
            Assert.Same(admissionCallback, held);
            Assert.True(rearmCallback.IsCompletedSuccessfully);
            Assert.False(held.IsCompleted);
            Assert.False(drains.HasPending);
            Assert.Equal(new[] { "rearm", "admit" }, stages);
            release.TrySetResult();
            await held.WaitAsync(QueuedSendProbeDeadline);
            Assert.All(drains.OwnedCompletions, task => Assert.True(task.IsCompletedSuccessfully));
            Assert.Equal(new[] { "rearm", "admit" }, stages);
        }, async () =>
        {
            release.TrySetResult();
            await drains.DrainAsync(QueuedSendProbeDeadline);
        }, _ => { });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedSend_RetryDriver_RejectsMissingScheduledWork(bool completesWithoutRearm)
    {
        var drains = new ControlledQueueDrains();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        if (completesWithoutRearm)
            _ = drains.Schedule(() => { calls++; return Task.CompletedTask; });

        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() =>
            drains.RunUntilAdmissionAsync(entered.Task, QueuedSendProbeDeadline));
        Assert.Equal(completesWithoutRearm ? 1 : 0, calls);
        Assert.False(entered.Task.IsCompleted);
        Assert.False(drains.HasPending);
        Assert.All(drains.OwnedCompletions, task => Assert.True(task.IsCompletedSuccessfully));
    }

    [Fact]
    public async Task QueuedSend_RetryDriver_PropagatesCallbackFailure()
    {
        var drains = new ControlledQueueDrains();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("Scheduled callback failure sentinel.");
        var callback = drains.Schedule(() => Task.FromException(failure));

        var observed = await Assert.ThrowsAsync<IOException>(() =>
            drains.RunUntilAdmissionAsync(entered.Task, QueuedSendProbeDeadline));
        Assert.Same(failure, observed);
        Assert.True(callback.IsFaulted);
        Assert.False(drains.HasPending);
        Assert.False(entered.Task.IsCompleted);
    }

    [Fact]
    public async Task QueuedSend_RetryDriver_CancellationAfterRearmDoesNotAbandonRunningWork()
    {
        var drains = new ControlledQueueDrains();
        using var phase = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stages = new List<string>();
        Task? successor = null;
        _ = drains.Schedule(() =>
        {
            stages.Add("rearm");
            successor = drains.Schedule(() =>
            {
                stages.Add("successor");
                successorStarted.TrySetResult();
                return release.Task;
            });
            return Task.CompletedTask;
        });
        Task<Task>? driving = null;
        await RunQueuedSendProbeAsync(async () =>
        {
            var operation = drains.RunUntilAdmissionAsync(entered.Task, QueuedSendProbeDeadline, phase.Token);
            driving = operation;
            await successorStarted.Task.WaitAsync(QueuedSendProbeDeadline);
            phase.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            Assert.Equal(phase.Token, error.CancellationToken);
            Assert.NotNull(successor);
            Assert.False(successor.IsCompleted);
            Assert.False(entered.Task.IsCompleted);
            Assert.False(drains.HasPending);
            Assert.Equal(new[] { "rearm", "successor" }, stages);
        }, async () =>
        {
            phase.Cancel();
            release.TrySetResult();
            await drains.DrainAsync(QueuedSendProbeDeadline);
            if (driving is not null)
            {
                try { await driving; }
                catch (OperationCanceledException) when (phase.IsCancellationRequested) { }
            }
            Assert.All(drains.OwnedCompletions, task => Assert.True(task.IsCompletedSuccessfully));
        }, _ => { });
    }

    [Fact]
    public async Task QueuedSend_RetryDriver_ExpiredBudgetCannotStartCapturedWork()
    {
        var drains = new ControlledQueueDrains();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var captured = drains.Schedule(() => { calls++; return Task.CompletedTask; });
        await RunQueuedSendProbeAsync(async () =>
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                drains.RunUntilAdmissionAsync(entered.Task, TimeSpan.Zero));
            Assert.Equal(0, calls);
            Assert.False(captured.IsCompleted);
            Assert.True(drains.HasPending);
            Assert.False(entered.Task.IsCompleted);
        }, () => drains.DrainAsync(QueuedSendProbeDeadline), _ => { });
        Assert.True(captured.IsCompletedSuccessfully);
        Assert.Equal(1, calls);
    }

    // Controls only when actual provider-scheduled work runs; it supplies no queue state or admission result.
    private sealed class ControlledQueueDrains
    {
        private readonly ConcurrentQueue<Drain> _pending = new();
        private readonly ConcurrentQueue<Drain> _owned = new();
        public int ScheduledCount => _owned.Count;
        public bool HasPending => !_pending.IsEmpty;
        public Task[] OwnedCompletions => _owned.Select(drain => drain.Completion).ToArray();
        public Task Schedule(Func<Task> work)
        {
            var drain = new Drain(work);
            _owned.Enqueue(drain);
            _pending.Enqueue(drain);
            return drain.Completion;
        }
        public Task RunNextAsync()
        {
            Assert.True(_pending.TryDequeue(out var drain), "The provider must schedule the drain before the test can run it.");
            return drain!.RunAsync();
        }
        public async Task<Task> RunUntilAdmissionAsync(
            Task admission, TimeSpan deadline, CancellationToken cancellationToken = default)
        {
            var started = Stopwatch.GetTimestamp();
            TimeSpan Remaining()
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = deadline - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException("Scheduled queue work did not reach admission within the phase budget.");
                return remaining;
            }

            Assert.False(admission.IsCompleted, "Admission must come from the scheduled work being driven.");
            while (true)
            {
                _ = Remaining();
                var running = RunNextAsync();
                // A real callback may only rearm the not-before delay. Observe its completion
                // before driving its actual successor; never reset the shared phase deadline.
                await Task.WhenAny(running, admission).WaitAsync(Remaining(), cancellationToken);
                _ = Remaining();
                if (running.IsCompleted) await running;
                if (admission.IsCompleted)
                {
                    await admission;
                    return running;
                }
            }
        }
        public async Task DrainAsync(TimeSpan deadline)
        {
            var drain = DrainOwnedAsync();
            try { await drain.WaitAsync(deadline); }
            catch (TimeoutException error) when (!drain.IsCompleted)
            {
                // A missed budget stays a failure, but never dispose beneath admitted work.
                // The test releases every bridge gate before this finite drain is joined.
                try { await drain; }
                catch (Exception lateError) { error.Data["LateDrainExceptionType"] = lateError.GetType().Name; }
                ExceptionDispatchInfo.Capture(error).Throw();
            }
        }
        private async Task DrainOwnedAsync()
        {
            do
            {
                while (_pending.TryDequeue(out var drain)) _ = drain.RunAsync();
                var owned = _owned.ToArray();
                await Task.WhenAll(owned.Select(item => item.Completion));
                if (_pending.IsEmpty && owned.Length == _owned.Count) return;
            } while (true);
        }
        private sealed class Drain(Func<Task> work)
        {
            private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _started;
            public Task Completion => _completion.Task;
            public Task RunAsync()
            {
                if (Interlocked.Exchange(ref _started, 1) == 0) _ = CompleteAsync();
                return Completion;
            }
            private async Task CompleteAsync()
            {
                try { await work(); _completion.TrySetResult(); }
                catch (Exception error) { _completion.TrySetException(error); }
            }
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task QueuedSend_ProbeCleanupJoinsAdmittedWorkAndPreservesPrimaryFailure(bool bodyFails, bool cleanupFails)
    {
        var drains = new ControlledQueueDrains();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = drains.Schedule(() => release.Task);
        var running = drains.RunNextAsync();
        var primary = new Xunit.Sdk.XunitException("Primary assertion sentinel");
        var cleanup = new IOException("Secondary content must not be recorded");
        string? recorded = "unobserved";
        try
        {
            var observed = await Record.ExceptionAsync(() => RunQueuedSendProbeAsync(
                () => bodyFails ? Task.FromException(primary) : Task.CompletedTask,
                async () =>
                {
                    release.TrySetResult();
                    await drains.DrainAsync(QueuedSendProbeDeadline);
                    Assert.True(admitted.IsCompletedSuccessfully);
                    if (cleanupFails) throw cleanup;
                }, type => recorded = type));
            Assert.True(running.IsCompletedSuccessfully);
            Assert.Equal(cleanupFails ? "IOException" : null, recorded);
            if (bodyFails) Assert.Same(primary, observed);
            else if (cleanupFails) Assert.Same(cleanup, observed);
            else Assert.Null(observed);
            if (observed is not null)
            {
                Assert.Equal(cleanupFails ? 1 : 0, observed.Data.Count);
                if (cleanupFails)
                    Assert.Equal("IOException", Assert.IsType<string>(observed.Data["QueuedSendCleanupExceptionType"]));
            }
        }
        finally
        {
            release.TrySetResult();
            await drains.DrainAsync(QueuedSendProbeDeadline);
        }
    }

    private static async Task RunQueuedSendProbeAsync(Func<Task> body, Func<Task> cleanup, Action<string?> diagnose)
    {
        ExceptionDispatchInfo? primary = null;
        Exception? cleanupFailure = null;
        Exception? diagnosticFailure = null;
        try { await body(); }
        catch (Exception error) { primary = ExceptionDispatchInfo.Capture(error); }
        finally
        {
            try { await cleanup(); }
            catch (Exception error) { cleanupFailure = error; }
            try { diagnose(cleanupFailure?.GetType().Name); }
            catch (Exception error) { diagnosticFailure = error; }
        }
        var failure = primary?.SourceException ?? cleanupFailure ?? diagnosticFailure;
        if (failure is null) return;
        if (cleanupFailure is not null) failure.Data["QueuedSendCleanupExceptionType"] = cleanupFailure.GetType().Name;
        if (diagnosticFailure is not null) failure.Data["QueuedSendDiagnosticExceptionType"] = diagnosticFailure.GetType().Name;
        (primary ?? ExceptionDispatchInfo.Capture(failure)).Throw();
    }

    [Fact]
    public async Task CancelQueuedMessageAsync_DeferredInFlightRetryRemovesQueuedCardWithoutAbortOrResend()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "in_flight" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "deferred");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() =>
        {
            var queued = GetQueuedMessages(snapshots[^1], "main");
            return bridge.SentMessages.Count == 2 &&
                queued.Count == 1 &&
                queued[0].Text == "deferred" &&
                queued[0].SendState == ChatQueuedMessageSendState.Queued;
        });

        var deferred = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        var canceled = await provider.CancelQueuedMessageAsync("main", deferred.Id);
        await Task.Delay(250);

        Assert.True(canceled);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(new[] { "first", "deferred" }, bridge.SentMessages);
        Assert.Empty(bridge.AbortedRunIds);
        Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.User && entry.Text == "deferred");
    }

    [Fact]
    public async Task QueuedSend_InFlightAckThenLifecycleBeforeRetry_PromotesWithoutResend()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "in_flight" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var lifecycleRaisedBeforeRetry = false;
        provider.Changed += (_, e) =>
        {
            if (lifecycleRaisedBeforeRetry || bridge.SentMessages.Count != 2)
                return;

            var queued = GetQueuedMessages(e.Snapshot, "main");
            if (queued.Count != 1 ||
                queued[0].Text != "Hello" ||
                queued[0].SendState != ChatQueuedMessageSendState.Queued)
            {
                return;
            }

            lifecycleRaisedBeforeRetry = true;
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
        };

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "Hello");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() =>
        {
            var queued = GetQueuedMessages(snapshots[^1], "main");
            return bridge.SentMessages.Count == 2 &&
                queued.Count == 1 &&
                queued[0].Text == "Hello" &&
                queued[0].SendState == ChatQueuedMessageSendState.Queued;
        });

        await WaitForConditionAsync(() =>
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Count(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "Hello") == 1);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "Hello",
        });
        await Task.Delay(250);

        Assert.True(lifecycleRaisedBeforeRetry);
        Assert.Equal(2, bridge.SentMessages.Count);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "Hello");
    }

    [Fact]
    public async Task QueuedSend_InFlightRetry_DoesNotSuppressLaterSameTextRemoteUserMessage()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "in_flight" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "Hello");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() =>
        {
            var queued = GetQueuedMessages(snapshots[^1], "main");
            return bridge.SentMessages.Count >= 2 &&
                queued.Count == 1 &&
                queued[0].Text == "Hello" &&
                queued[0].SendState == ChatQueuedMessageSendState.Queued;
        });

        await WaitForConditionAsync(() =>
            bridge.SentMessages.Count >= 3 &&
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Count(entry =>
                entry.Kind == ChatTimelineItemKind.User && entry.Text == "Hello") == 1,
            attempts: 200);

        Assert.Equal(bridge.SentIdempotencyKeys[1], bridge.SentIdempotencyKeys[2]);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "Hello",
        });
        Assert.Single(snapshots[^1].Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.User && entry.Text == "Hello");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "Hello",
        });
        await WaitForConditionAsync(() =>
            snapshots[^1].Timelines["main"].Entries.Count(entry =>
                entry.Kind == ChatTimelineItemKind.User && entry.Text == "Hello") == 2);
    }

    [Fact]
    public async Task QueuedSend_InFlightAckWhileDifferentRunActive_RequeuesWithoutPromoting()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "in_flight" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        var releaseInFlightAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayFirstStuckAttempt = true;
        bridge.SendBehavior = (message, _, _) =>
        {
            if (message == "stuck" && delayFirstStuckAttempt)
            {
                delayFirstStuckAttempt = false;
                return releaseInFlightAck.Task;
            }

            return Task.CompletedTask;
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "stuck");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-run"));
        releaseInFlightAck.SetResult();
        await WaitForConditionAsync(() =>
        {
            var queued = GetQueuedMessages(snapshots[^1], "main");
            return queued.Count == 1 &&
                queued[0].Text == "stuck" &&
                queued[0].SendState == ChatQueuedMessageSendState.Queued &&
                snapshots[^1].Timelines["main"].Entries.Count(e =>
                    e.Kind == ChatTimelineItemKind.User && e.Text == "stuck") == 0;
        });

        Assert.Equal(2, bridge.SentMessages.Count);
        var firstAttemptKey = bridge.SentIdempotencyKeys[1];

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "remote-run"));
        await WaitForConditionAsync(() =>
            bridge.SentMessages.Count >= 3 &&
            GetQueuedMessages(snapshots[^1], "main").Count == 0 &&
            snapshots[^1].Timelines["main"].Entries.Count(e =>
                e.Kind == ChatTimelineItemKind.User && e.Text == "stuck") == 1,
            attempts: 200);

        Assert.Equal(firstAttemptKey, bridge.SentIdempotencyKeys[2]);
    }

    [Fact]
    public async Task DirectSend_InFlightAckWithoutLifecycle_FailsInsteadOfLeavingTurnActive()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "in_flight" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.SendMessageAsync("main", "direct"));

        Assert.Contains("in_flight", ex.Message, StringComparison.Ordinal);
        var snapshot = snapshots[^1];
        Assert.False(snapshot.Timelines["main"].TurnActive);
        Assert.Contains(snapshot.Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.Status &&
            entry.Text.Contains("in_flight", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DirectSend_TimeoutAckWithRunId_PromotesAndEndsTheFailedRun()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-timeout", Status = "timeout" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        Assert.True(await provider.SendMessageReportingAcceptanceAsync("main", "direct timeout"));
        var snapshot = snapshots[^1];
        Assert.False(snapshot.Timelines["main"].TurnActive);
        Assert.Empty(GetQueuedMessages(snapshot, "main"));
        Assert.Contains(snapshot.Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.User &&
            entry.Text == "direct timeout");
        Assert.Contains(snapshot.Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.Status &&
            entry.Text.Contains("timeout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QueuedSend_TimeoutAckWithRunId_PromotesAndEndsTheFailedRun()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-timeout", Status = "timeout" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "queued timeout");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() => snapshots[^1].Timelines["main"].Entries.Any(entry =>
            entry.Kind == ChatTimelineItemKind.User && entry.Text == "queued timeout"));

        var snapshot = snapshots[^1];
        Assert.Empty(GetQueuedMessages(snapshot, "main"));
        Assert.False(snapshot.Timelines["main"].TurnActive);
        Assert.Contains(snapshot.Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.User &&
            entry.Text == "queued timeout");
        Assert.Contains(snapshot.Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.Status &&
            entry.Text.Contains("timeout", StringComparison.Ordinal));
        Assert.Equal(new[] { "first", "queued timeout" }, bridge.SentMessages);
    }

    [Fact]
    public async Task SendMessageAsync_FailedQueuedCardDoesNotForceNextSendToQueue()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "failed", Error = "queued failed" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "failed queued");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() => HasFailedQueuedMessage(snapshots[^1], "main", "failed queued"));

        var beforeNextSendSnapshotCount = snapshots.Count;
        await provider.SendMessageAsync("main", "after failure");

        var queued = GetQueuedMessages(snapshots[^1], "main");
        Assert.Single(queued, message =>
            message.Text == "failed queued" &&
            message.SendState == ChatQueuedMessageSendState.Failed);
        Assert.DoesNotContain(snapshots.Skip(beforeNextSendSnapshotCount), snapshot =>
            GetQueuedMessages(snapshot, "main").Any(message => message.Text == "after failure"));
        Assert.Contains(snapshots[^1].Timelines["main"].Entries, entry =>
            entry.Kind == ChatTimelineItemKind.User &&
            entry.Text == "after failure");
    }

    [Fact]
    public async Task QueuedSend_RepeatedInFlightAckWithoutLifecycle_EventuallyFails()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        for (var i = 0; i < 13; i++)
            bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-stuck", Status = "in_flight" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "stuck");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        await WaitForConditionAsync(() => bridge.SentMessages.Count >= 2);

        for (var i = 0; i < 20 && !HasFailedQueuedMessage(snapshots[^1], "main", "stuck"); i++)
        {
            bridge.RaiseSessions(new[] { MainSession() });
            await Task.Delay(10);
        }
        await WaitForConditionAsync(() => HasFailedQueuedMessage(snapshots[^1], "main", "stuck"), attempts: 1000);

        var failed = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal("stuck", failed.Text);
        Assert.Equal(ChatQueuedMessageSendState.Failed, failed.SendState);
        Assert.Contains("in_flight", failed.ErrorText, StringComparison.Ordinal);
        Assert.Single(bridge.SentIdempotencyKeys.Skip(1).Distinct(StringComparer.Ordinal));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Text.Contains("in_flight", StringComparison.Ordinal));
    }

    [Fact]
    public async Task QueuedSend_AckPromotionKeepsRunMappingUntilTerminalCleanup()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first response",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() => GetQueuedMessages(snapshots[^1], "main").Count == 0);

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-2"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "second response",
            State = "final",
        });

        Assert.Contains(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "second response");
    }

    [Fact]
    public async Task IdentitylessIdenticalAssistant_DropsBeforeQueuedUserBoundaryButAllowsCurrentRunResponse()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "OK",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() => GetQueuedMessages(snapshots[^1], "main").Count == 0);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "OK",
            State = "final",
        });

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(
            new[] { "first", "OK", "second" },
            snapshots[^1].Timelines["main"].Entries
                .Where(e => e.Kind is ChatTimelineItemKind.User or ChatTimelineItemKind.Assistant)
                .Select(e => e.Text)
                .ToArray());

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));

        var entries = snapshots[^1].Timelines["main"].Entries;
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(
            new[] { "first", "OK", "second" },
            entries
                .Where(e => e.Kind is ChatTimelineItemKind.User or ChatTimelineItemKind.Assistant)
                .Select(e => e.Text)
                .ToArray());

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "OK",
            State = "final",
        });

        Assert.Equal(
            new[] { "first", "OK", "second", "OK" },
            snapshots[^1].Timelines["main"].Entries
                .Where(e => e.Kind is ChatTimelineItemKind.User or ChatTimelineItemKind.Assistant)
                .Select(e => e.Text)
                .ToArray());
    }

    [Fact]
    public async Task QueuedReplies_IgnoreIdentitylessRetransmitsAndStayMatchedToPrompts()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-a", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-b", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-c", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-d", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "a");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-a"));
        await provider.SendMessageAsync("main", "b");
        await provider.SendMessageAsync("main", "c");
        await provider.SendMessageAsync("main", "d");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ack - a",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ack - a",
            State = "final",
        });

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-b"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ack - b",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 3; i++)
            await Task.Delay(10);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ack - b",
            State = "final",
        });

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-c"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ack - c",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 4; i++)
            await Task.Delay(10);
        await WaitForConditionAsync(() => GetQueuedMessages(snapshots[^1], "main").Count == 0);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ack - c",
            State = "final",
        });

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-d"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ack - d",
            State = "final",
        });

        Assert.Equal(new[] { "a", "b", "c", "d" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(
            new[] { "a", "ack - a", "b", "ack - b", "c", "ack - c", "d", "ack - d" },
            snapshots[^1].Timelines["main"].Entries
                .Where(e => e.Kind is ChatTimelineItemKind.User or ChatTimelineItemKind.Assistant)
                .Select(e => e.Text)
                .ToArray());
    }

    [Fact]
    public async Task DroppedIdentitylessAssistant_IsNotReplayedAfterSendingPromptFails()
    {
        var secondSendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { Status = "failed", Error = "boom" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-3", Status = "started" });
        bridge.SendBehavior = (_, _, _) =>
        {
            sendCount++;
            return sendCount == 2 ? secondSendGate.Task : Task.CompletedTask;
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");
        await provider.SendMessageAsync("main", "third");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "OK",
            State = "final",
        });
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "OK",
            State = "final",
        });

        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "OK");

        secondSendGate.SetResult();
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 3; i++)
            await Task.Delay(10);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-3"));

        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "OK");
    }

    [Fact]
    public async Task IdentifiedDuplicateAssistant_DoesNotPromoteNextQueuedMessage()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");
        var firstFinal = new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "OK",
            State = "final",
            OpenClawId = "assistant-1",
            OpenClawSeq = 10,
        };
        bridge.RaiseChat(firstFinal);
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);

        bridge.RaiseChat(firstFinal);

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "OK");
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-2"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "cumulative prefix\nOK",
            State = "final",
            OpenClawId = "assistant-1",
            OpenClawSeq = 10,
        });

        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "OK");
        Assert.DoesNotContain(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text.Contains("cumulative prefix"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
    }

    [Fact]
    public async Task AssistantFinal_ClearsLocalTurnStateForNextRemoteLifecycleStart()
    {
        var historyCalls = 0;
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ =>
        {
            historyCalls++;
            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = new[]
                {
                    new ChatMessageInfo { SessionKey = "main", Role = "user", Text = "remote prompt" },
                },
            });
        };
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-local", Status = "started" });
        await provider.LoadAsync();

        await provider.SendMessageAsync("main", "local prompt");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-local"));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "local response",
            State = "final",
        });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-remote"));
        for (var i = 0; i < 20 && historyCalls == 0; i++)
            await Task.Delay(10);

        Assert.True(historyCalls > 0);
    }

    [Fact]
    public async Task AssistantRetransmit_WithNewGatewayIdStillMatchesPriorSequenceOnlyFrame()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "stable response",
            State = "final",
            OpenClawSeq = 10,
        });
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "stable response",
            State = "final",
            OpenClawId = "message-10",
            OpenClawSeq = 10,
        });

        Assert.Empty(snapshots);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "cumulative prefix\nstable response",
            State = "final",
            OpenClawId = "message-10",
            OpenClawSeq = 10,
        });

        Assert.Empty(snapshots);
        var current = await provider.LoadAsync();
        Assert.Single(current.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "stable response");
    }

    [Fact]
    public async Task AgentEvent_ReasoningDelta_AccumulatesReasoningEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"thinking… "}"""));
        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"step 2."}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatTimelineItemKind.Reasoning, entry.Kind);
        Assert.Equal("thinking… step 2.", entry.Text);
    }

    [Fact]
    public async Task AgentEvent_ReasoningItemEnd_StartsFreshReasoningBubble()
    {
        // Regression: when the model reasons → tool → reasons again within
        // a single turn, the second reasoning pass must render as its own
        // bubble. The gateway brackets each pass with
        // stream:"item", kind:"reasoning", phase:"start|end" — without
        // honoring the end marker the second pass concatenates into the
        // first bubble instead of replacing it.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"first pass"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item", """{"kind":"reasoning","phase":"end","itemId":"r1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"second pass"}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var reasoningEntries = timeline.Entries.Where(e => e.Kind == ChatTimelineItemKind.Reasoning).ToList();
        Assert.Equal(2, reasoningEntries.Count);
        Assert.Equal("first pass", reasoningEntries[0].Text);
        Assert.Equal("second pass", reasoningEntries[1].Text);
    }

    [Fact]
    public async Task AgentEvent_ReasoningItemStart_IsIgnored()
    {
        // Only phase=end closes the bubble; phase=start is informational
        // and must not produce a stray timeline entry.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item", """{"kind":"reasoning","phase":"start","itemId":"r1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("reasoning", """{"delta":"only pass"}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatTimelineItemKind.Reasoning, entry.Kind);
        Assert.Equal("only pass", entry.Text);
    }

    [Fact]
    public async Task StopResponseAsync_WithActiveRun_CallsAbortRpc()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-42"));

        await provider.StopResponseAsync("main");

        Assert.Single(bridge.AbortedRunIds);
        Assert.Equal("run-42", bridge.AbortedRunIds[0]);
    }

    [Fact]
    public async Task StopResponseAsync_WithoutActiveRun_DoesNotCallAbort()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        await provider.StopResponseAsync("main");

        Assert.Empty(bridge.AbortedRunIds);
    }

    [Fact]
    public async Task StopResponseAsync_AfterLifecycleEnd_NoLongerAborts()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-9"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-9"));

        await provider.StopResponseAsync("main");

        Assert.Empty(bridge.AbortedRunIds);
    }

    [Fact]
    public async Task StopResponseAsync_WithQueuedFollowUp_WaitsForConfirmedTerminalEvent()
    {
        var dispatchDeadline = TimeSpan.FromMilliseconds(200);
        var followUpEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFollowUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource<ChatDataSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using var providerLifetime = provider;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendBehavior = (_, _, _) =>
        {
            if (Interlocked.Increment(ref sendCount) != 2)
                return Task.CompletedTask;
            followUpEntered.TrySetResult();
            return releaseFollowUp.Task;
        };
        provider.Changed += (_, e) =>
        {
            if (GetQueuedMessages(e.Snapshot, "main").Count == 0 &&
                e.Snapshot.Timelines.TryGetValue("main", out var timeline) &&
                timeline.Entries.Any(item => item.Kind == ChatTimelineItemKind.User && item.Text == "second"))
                committed.TrySetResult(e.Snapshot);
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");

        await provider.StopResponseAsync("main");

        Assert.Equal(new[] { "first" }, bridge.SentMessages);
        var waiting = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal(ChatQueuedMessageSendState.Queued, waiting.SendState);

        ChatDataSnapshot committedSnapshot;
        try
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
            await followUpEntered.Task.WaitAsync(dispatchDeadline);

            Assert.Contains("run-1", bridge.AbortedRunIds);
            Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
            var sending = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
            Assert.Equal("second", sending.Text);
            Assert.Equal(ChatQueuedMessageSendState.Sending, sending.SendState);
            Assert.False(committed.Task.IsCompleted);

            releaseFollowUp.TrySetResult();
            committedSnapshot = await committed.Task.WaitAsync(dispatchDeadline);
        }
        finally
        {
            releaseFollowUp.TrySetResult();
        }
        Assert.Contains("run-1", bridge.AbortedRunIds);
        Assert.Equal(new[] { "first", "second" }, bridge.SentMessages);
        Assert.Empty(GetQueuedMessages(committedSnapshot, "main"));
        Assert.Single(committedSnapshot.Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");
    }

    [Fact]
    public async Task QueuedDispatch_AssistantBeforeLifecycle_PromotesEachPromptOnce()
    {
        var secondSendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-2", Status = "started" });
        bridge.SendBehavior = (_, _, _) => ++sendCount == 2 ? secondSendGate.Task : Task.CompletedTask;
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.SendMessageAsync("main", "first");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        await provider.SendMessageAsync("main", "second");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        for (var i = 0; i < 20 && bridge.SentMessages.Count < 2; i++)
            await Task.Delay(10);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "second response",
            State = "delta",
        });

        Assert.Empty(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Single(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "second");

        secondSendGate.SetResult();
    }

    [Fact]
    public async Task LoadHistoryAsync_FoldsTranscriptIntoTimeline()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "sess-uuid-123",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user", Text = "Hi", State = "final" },
                new ChatMessageInfo { Role = "assistant", Text = "Hello!", State = "final" },
                new ChatMessageInfo { Role = "user", Text = "Bye", State = "final" }
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Equal(3, timeline.Entries.Count);
        Assert.Equal(ChatTimelineItemKind.User, timeline.Entries[0].Kind);
        Assert.Equal("Hi", timeline.Entries[0].Text);
        Assert.Equal(ChatTimelineItemKind.Assistant, timeline.Entries[1].Kind);
        Assert.Equal("Hello!", timeline.Entries[1].Text);
        Assert.Equal(ChatTimelineItemKind.User, timeline.Entries[2].Kind);
        Assert.False(timeline.TurnActive);
    }

    [Fact]
    public async Task LoadHistoryAsync_AssistantNoReply_IsSuppressed()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user", Text = "Hi", State = "final" },
                new ChatMessageInfo { Role = "assistant", Text = "no_reply", State = "final" },
                new ChatMessageInfo { Role = "assistant", Text = "Visible", State = "final" }
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Equal(["Hi", "Visible"], timeline.Entries.Select(e => e.Text).ToArray());
    }

    [Fact]
    public async Task LoadHistoryAsync_MultipleAssistantTurns_PreservesEachAsSeparateEntry()
    {
        // Regression test: previously every ChatMessageEvent would upsert the
        // active assistant entry, collapsing N assistant messages into 1. The
        // fix is to bracket each assistant message with ChatTurnEndEvent.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user",      Text = "Q1", State = "final", Ts = 1 },
                new ChatMessageInfo { Role = "assistant", Text = "A1", State = "final", Ts = 2 },
                new ChatMessageInfo { Role = "user",      Text = "Q2", State = "final", Ts = 3 },
                new ChatMessageInfo { Role = "assistant", Text = "A2", State = "final", Ts = 4 },
                new ChatMessageInfo { Role = "user",      Text = "Q3", State = "final", Ts = 5 },
                new ChatMessageInfo { Role = "assistant", Text = "A3", State = "final", Ts = 6 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Equal(6, timeline.Entries.Count);
        Assert.Equal(new[] { "Q1", "A1", "Q2", "A2", "Q3", "A3" },
            timeline.Entries.Select(e => e.Text).ToArray());
        Assert.Equal(new[]
        {
            ChatTimelineItemKind.User,      ChatTimelineItemKind.Assistant,
            ChatTimelineItemKind.User,      ChatTimelineItemKind.Assistant,
            ChatTimelineItemKind.User,      ChatTimelineItemKind.Assistant,
        }, timeline.Entries.Select(e => e.Kind).ToArray());
    }

    [Fact]
    public async Task LoadHistoryAsync_SystemRole_RendersAsDimStatusEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user",      Text = "Hello",   State = "final", Ts = 1 },
                new ChatMessageInfo { Role = "system",    Text = "ctx",     State = "final", Ts = 2 },
                new ChatMessageInfo { Role = "assistant", Text = "Hi back", State = "final", Ts = 3 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Equal(3, timeline.Entries.Count);
        Assert.Equal(ChatTimelineItemKind.User, timeline.Entries[0].Kind);
        Assert.Equal(ChatTimelineItemKind.Status, timeline.Entries[1].Kind);
        Assert.Equal("ctx", timeline.Entries[1].Text);
        Assert.Equal(ChatTone.Dim, timeline.Entries[1].Tone);
        Assert.Equal(ChatTimelineItemKind.Assistant, timeline.Entries[2].Kind);
        Assert.Equal("Hi back", timeline.Entries[2].Text);
    }

    [Theory]
    [InlineData("toolresult")]
    [InlineData("tool_result")]
    public async Task LoadHistoryAsync_ToolResultRole_RendersAsToolChipEvenWithoutHeuristicMatch(string role)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = role, Text = "(no output)", State = "final", Ts = 1 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.ToolCall, entry.Kind);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("(no output)", entry.ToolOutput);
    }

    [Fact]
    public async Task LoadHistoryAsync_StructuredToolBlocks_CorrelatesInputAndOutput()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Text = "",
                    State = "final",
                    Ts = 1,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-1",
                            ToolName = "exec",
                            Args = JsonSerializer.Deserialize<JsonElement>(
                                """{"command":"pwd","workdir":"/workspace","yieldMs":1000}"""),
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = "toolResult",
                    Text = "",
                    State = "final",
                    Ts = 2,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Result,
                            CallId = "call-1",
                            ToolName = "exec",
                            Text = "/workspace",
                        },
                    ],
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.ToolCall, entry.Kind);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("pwd", entry.ToolArgs?["command"]?.GetValue<string>());
        Assert.Equal("/workspace", entry.ToolOutput);
    }

    [Fact]
    public async Task LoadHistoryAsync_KeyedCallAndFlattenedResult_AvoidIdentityCollision()
    {
        using var tempDir = new TempDirectory();
        var cachePath = Path.Combine(
            tempDir.DirectoryPath,
            "tool-metadata.json");
        File.WriteAllText(
            cachePath,
            JsonSerializer.Serialize(
                new Dictionary<string, List<ChatMetadataStore.CachedToolMeta>>
                {
                    ["session-1"] =
                    [
                        new()
                        {
                            Ts = 100,
                            ToolName = "Bash",
                            Label = "cached flattened command",
                            ToolCallId = "unverified-flat-id",
                            RunId = "unverified-flat-run",
                            ToolArgs = new JsonObject
                            {
                                ["command"] = "echo flattened",
                            },
                            IdentityStrength =
                                ChatToolIdentityStrength.Specific,
                        },
                        new()
                        {
                            Ts = 200,
                            ToolName = "Exec",
                            Label = "cached structured command",
                            ToolCallId = "history-tool-0",
                            IdentityStrength =
                                ChatToolIdentityStrength.Specific,
                        },
                    ],
                }));
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()],
            toolMetaCachePath: cachePath);
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Ts = 200,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "history-tool-0",
                            ToolName = "Exec",
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = "toolresult",
                    Text = "flattened output",
                    Ts = 300,
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        Assert.Collection(
            snapshots[^1].Timelines["main"].Entries,
            structured =>
            {
                Assert.Equal("history-tool-0", structured.ToolCallId);
                Assert.Equal("Exec", structured.ToolName);
                Assert.Equal(
                    ChatToolCallStatus.Interrupted,
                    structured.ToolResult);
                Assert.Null(structured.ToolOutput);
            },
            flattened =>
            {
                Assert.Equal("history-tool-1", flattened.ToolCallId);
                Assert.NotEqual(
                    "unverified-flat-id",
                    flattened.ToolCallId);
                Assert.Null(flattened.ToolRunId);
                Assert.Equal("Bash", flattened.ToolName);
                Assert.Equal(
                    "echo flattened",
                    flattened.ToolArgs?["command"]?.GetValue<string>());
                Assert.Equal("flattened output", flattened.ToolOutput);
                Assert.Equal(ChatToolCallStatus.Success, flattened.ToolResult);
            });
    }

    [Fact]
    public async Task LoadHistoryAsync_VerifiedIdMissStopsPositionalEnrichment()
    {
        using var tempDir = new TempDirectory();
        var cachePath = Path.Combine(
            tempDir.DirectoryPath,
            "tool-metadata.json");
        File.WriteAllText(
            cachePath,
            JsonSerializer.Serialize(
                new Dictionary<string, List<ChatMetadataStore.CachedToolMeta>>
                {
                    ["session-1"] =
                    [
                        new()
                        {
                            Ts = 100,
                            ToolName = "Bash",
                            Label = "stale positional command",
                            ToolArgs = new JsonObject
                            {
                                ["command"] = "stale command",
                            },
                            IdentityStrength =
                                ChatToolIdentityStrength.Specific,
                        },
                        new()
                        {
                            Ts = 200,
                            ToolName = "Read",
                            ToolCallId = "call-b",
                            IdentityStrength =
                                ChatToolIdentityStrength.Specific,
                        },
                    ],
                }));
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()],
            toolMetaCachePath: cachePath);
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Ts = 100,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-a",
                            ToolName = "Exec",
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Ts = 200,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-b",
                            ToolName = "Read",
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = "toolresult",
                    Text = "unrelated flattened output",
                    Ts = 300,
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var flattened = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.ToolOutput == "unrelated flattened output");
        Assert.NotEqual("Bash", flattened.ToolName);
        Assert.NotEqual(
            "stale positional command",
            flattened.Text);
        Assert.Null(flattened.ToolArgs);
        Assert.Equal("history-tool-0", flattened.ToolCallId);
    }

    [Fact]
    public async Task LoadHistoryAsync_PairedDuplicateResultsKeepPositionalEnrichment()
    {
        using var tempDir = new TempDirectory();
        var cachePath = Path.Combine(
            tempDir.DirectoryPath,
            "tool-metadata.json");
        File.WriteAllText(
            cachePath,
            JsonSerializer.Serialize(
                new Dictionary<string, List<ChatMetadataStore.CachedToolMeta>>
                {
                    ["session-1"] =
                    [
                        new()
                        {
                            Ts = 100,
                            ToolName = "Read",
                            ToolCallId = "call-x",
                        },
                        new()
                        {
                            Ts = 250,
                            ToolName = "Bash",
                            Label = "flattened command",
                            ToolArgs = new JsonObject
                            {
                                ["command"] = "echo flattened",
                            },
                        },
                    ],
                }));
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()],
            toolMetaCachePath: cachePath);
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Ts = 100,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-x",
                            ToolName = "Read",
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = "developer",
                    Text = "turn boundary",
                    Ts = 150,
                },
                new ChatMessageInfo
                {
                    Role = "toolresult",
                    Ts = 200,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Result,
                            CallId = "call-x",
                            ToolName = "Read",
                            Text = "read output",
                        },
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Result,
                            CallId = "call-x",
                            ToolName = "Read",
                            Text = "more read output",
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = "toolresult",
                    Text = "flattened output",
                    Ts = 300,
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var flattened = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.ToolOutput == "flattened output");
        Assert.Equal("Bash", flattened.ToolName);
        Assert.Equal("flattened command", flattened.Text);
        Assert.Equal(
            "echo flattened",
            flattened.ToolArgs?["command"]?.GetValue<string>());
    }

    [Fact]
    public async Task LoadHistoryAsync_SyntheticToolIdsSkipReservedStructuredIds()
    {
        var (bridge, provider, snapshots, _) =
            CreateProvider([MainSession()]);
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Ts = 100,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "history-tool-0",
                            ToolName = "Exec",
                        },
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "history-tool-2",
                            ToolName = "Read",
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = "toolresult",
                    Text = "first flattened",
                    Ts = 200,
                },
                new ChatMessageInfo
                {
                    Role = "toolresult",
                    Text = "second flattened",
                    Ts = 300,
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var flattened = snapshots[^1].Timelines["main"].Entries
            .Where(entry => entry.ToolOutput is not null)
            .ToArray();
        Assert.Equal(
            ["history-tool-1", "history-tool-3"],
            flattened.Select(entry => entry.ToolCallId));
        Assert.Equal(
            ["first flattened", "second flattened"],
            flattened.Select(entry => entry.ToolOutput));
    }

    [Fact]
    public async Task AccessibilityHistoryCollisionFixture_UsesCurrentHistoryOwners()
    {
        using var tempDir = new TempDirectory();
        var (provider, bridge) =
            AccessibilityHistoryCollisionFixture.CreateForTesting(
                tempDir.DirectoryPath,
                name => name switch
                {
                    "OPENCLAW_ACCESSIBILITY_TEST_CHAT" => "1",
                    "OPENCLAW_ACCESSIBILITY_TEST_CHAT_FIXTURE" =>
                        AccessibilityHistoryCollisionFixture.FixtureName,
                    "OPENCLAW_TRAY_DATA_DIR" => tempDir.DirectoryPath,
                    _ => null,
                });
        await using var providerScope = provider;

        var snapshot = await provider.LoadAsync();

        Assert.Equal(1, bridge.HistoryRequestCount);
        Assert.Collection(
            snapshot.Timelines[
                AccessibilityHistoryCollisionFixture.ThreadId].Entries,
            structured =>
            {
                Assert.Equal("history-tool-0", structured.ToolCallId);
                Assert.Equal("Exec", structured.ToolName);
                Assert.Equal(
                    ChatToolCallStatus.Interrupted,
                    structured.ToolResult);
            },
            flattened =>
            {
                Assert.Equal("history-tool-1", flattened.ToolCallId);
                Assert.Equal("Bash", flattened.ToolName);
                Assert.Equal(
                    "flattened output owned by history-tool-1",
                    flattened.ToolOutput);
            });
    }

    [Fact]
    public async Task LoadHistoryAsync_StringEncodedToolArguments_PreservesSafeInput()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    State = "final",
                    Ts = 1,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-1",
                            ToolName = "exec",
                            Args = JsonSerializer.SerializeToElement(
                                """{"command":"pwd","workdir":"/workspace"}"""),
                        },
                    ],
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("pwd", entry.ToolArgs?["command"]?.GetValue<string>());
        Assert.False(entry.ToolArgs?.ContainsKey("workdir"));
    }

    [Fact]
    public async Task LoadHistoryAsync_AfterRestart_ReplaysSanitizedArgumentsWithoutLocalPersistence()
    {
        using var tempDir = new TempDirectory();
        var cachePath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        static ChatHistoryInfo History() => new()
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    State = "final",
                    Ts = 1,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-1",
                            ToolName = "exec",
                            Args = JsonSerializer.SerializeToElement(
                                """{"command":"curl https://example.test --token abcdef1234567890ghij","workdir":"C:\\private"}"""),
                        },
                    ],
                },
            ],
        };

        var first = CreateProvider(
            new[] { MainSession() },
            toolMetaCachePath: cachePath);
        first.bridge.HistoryBehavior = _ => Task.FromResult(History());
        await first.provider.LoadHistoryAsync("main");
        await first.provider.DisposeAsync();

        var second = CreateProvider(
            new[] { MainSession() },
            toolMetaCachePath: cachePath);
        second.bridge.HistoryBehavior = _ => Task.FromResult(History());
        await second.provider.LoadHistoryAsync("main");

        var entry = Assert.Single(second.snapshots[^1].Timelines["main"].Entries);
        var command = entry.ToolArgs?["command"]?.GetValue<string>();
        Assert.NotNull(command);
        Assert.DoesNotContain(
            "abcdef1234567890ghij",
            command,
            StringComparison.Ordinal);
        Assert.False(entry.ToolArgs?.ContainsKey("workdir"));
        Assert.False(File.Exists(cachePath));
        await second.provider.DisposeAsync();
    }

    [Theory]
    [InlineData("toolResult")]
    [InlineData("tool_result")]
    public async Task LoadHistoryAsync_StringToolResult_CompletesOriginalCall(string role)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    State = "final",
                    Ts = 1,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-1",
                            ToolName = "exec",
                            Args = JsonSerializer.Deserialize<JsonElement>("""{"command":"pwd"}"""),
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    Role = role,
                    Text = "/workspace",
                    State = "final",
                    Ts = 2,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Result,
                            CallId = "call-1",
                            ToolName = "exec",
                            Text = "/workspace",
                        },
                    ],
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("call-1", entry.ToolCallId);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("/workspace", entry.ToolOutput);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadHistoryAsync_AbortedUserBeforeToolFirstAssistant_SuppressesEntireAssistantMessage(
        bool includeTrailingText)
    {
        var tool = new ChatToolContentInfo
        {
            Kind = ChatToolContentKind.Call,
            CallId = "call-1",
            ToolName = "exec",
            Args = JsonSerializer.Deserialize<JsonElement>("""{"command":"pwd"}"""),
        };
        var contentParts = new List<ChatMessageContentPartInfo>
        {
            new()
            {
                Kind = ChatMessageContentPartKind.Tool,
                Tool = tool,
            },
        };
        if (includeTrailingText)
        {
            contentParts.Add(new ChatMessageContentPartInfo
            {
                Kind = ChatMessageContentPartKind.Text,
                Text = "partial answer",
            });
        }

        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        MarkPersistedMessageAborted(provider, "main", "aborted-user");
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "user",
                    Text = "run it",
                    State = "final",
                    Ts = 1,
                    OpenClawId = "aborted-user",
                },
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Text = includeTrailingText ? "partial answer" : string.Empty,
                    State = "final",
                    Ts = 2,
                    ToolContent = [tool],
                    ContentParts = contentParts,
                },
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Text = "next response",
                    State = "final",
                    Ts = 3,
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        Assert.Collection(
            snapshots[^1].Timelines["main"].Entries,
            entry =>
            {
                Assert.Equal(ChatTimelineItemKind.User, entry.Kind);
                Assert.Equal("run it", entry.Text);
            },
            entry =>
            {
                Assert.Equal(ChatTimelineItemKind.Status, entry.Kind);
                Assert.Equal("Response was stopped", entry.Text);
                Assert.Equal(ChatTone.Warning, entry.Tone);
            },
            entry =>
            {
                Assert.Equal(ChatTimelineItemKind.Assistant, entry.Kind);
                Assert.Equal("next response", entry.Text);
            });
    }

    [Fact]
    public async Task LoadHistoryAsync_InterleavedContentParts_PreserveChronologyAndCorrelation()
    {
        var call = new ChatToolContentInfo
        {
            Kind = ChatToolContentKind.Call,
            CallId = "call-1",
            ToolName = "exec",
            Args = JsonSerializer.Deserialize<JsonElement>("""{"command":"pwd"}"""),
        };
        var result = new ChatToolContentInfo
        {
            Kind = ChatToolContentKind.Result,
            CallId = "call-1",
            ToolName = "exec",
            Text = "/workspace",
        };
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Text = "Before\nMiddle\nAfter",
                    State = "final",
                    Ts = 1,
                    ToolContent = [call, result],
                    ContentParts =
                    [
                        new ChatMessageContentPartInfo
                        {
                            Kind = ChatMessageContentPartKind.Text,
                            Text = "Before",
                        },
                        new ChatMessageContentPartInfo
                        {
                            Kind = ChatMessageContentPartKind.Tool,
                            Tool = call,
                        },
                        new ChatMessageContentPartInfo
                        {
                            Kind = ChatMessageContentPartKind.Text,
                            Text = "Middle",
                        },
                        new ChatMessageContentPartInfo
                        {
                            Kind = ChatMessageContentPartKind.Tool,
                            Tool = result,
                        },
                        new ChatMessageContentPartInfo
                        {
                            Kind = ChatMessageContentPartKind.Text,
                            Text = "After",
                        },
                    ],
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var entries = snapshots[^1].Timelines["main"].Entries;
        Assert.Collection(
            entries,
            entry =>
            {
                Assert.Equal(ChatTimelineItemKind.Assistant, entry.Kind);
                Assert.Equal("Before", entry.Text);
            },
            entry =>
            {
                Assert.Equal(ChatTimelineItemKind.ToolCall, entry.Kind);
                Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
                Assert.Equal("/workspace", entry.ToolOutput);
            },
            entry =>
            {
                Assert.Equal(ChatTimelineItemKind.Assistant, entry.Kind);
                Assert.Equal("Middle", entry.Text);
            },
            entry =>
            {
                Assert.Equal(ChatTimelineItemKind.Assistant, entry.Kind);
                Assert.Equal("After", entry.Text);
            });
    }

    [Theory]
    [InlineData(true, false, false, "Saved thought")]
    [InlineData(false, false, false, "Live thought")]
    [InlineData(false, true, false, null)]
    [InlineData(false, false, true, null)]
    public async Task ThinkingFinal_UsesSavedContentOrOnlyTheUnreceiptedNonemptyTail(
        bool savedThought, bool emptyTail, bool receipt, string? expectedThought)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
            bridge.RaiseAgent(MakeAgentEvent("thinking", """{"itemId":"i","text":"Live thought"}""", runId: "r"));
            Assert.Equal("Live thought", snapshots[^1].Timelines["main"].ReasoningStream!.Items[0].Text);
            if (emptyTail)
                bridge.RaiseAgent(MakeAgentEvent("thinking", """{"itemId":"tail","text":""}""", runId: "r"));
            if (receipt)
                bridge.RaiseAgent(MakeAgentEvent("thinking",
                    """{"phase":"persisted","itemId":"i","messageRunId":"r","messageId":"saved-other"}""", runId: "r"));
            bridge.RaiseChat(AssistantDelta("Ans", "r"));
            var answerId = Assert.Single(snapshots[^1].Timelines["main"].Entries).Id;
            using var json = JsonDocument.Parse("""
                {"messages":[{"role":"assistant","phase":"final_answer","__openclaw":{"id":"m","runId":"r"},"content":[
                """ + (savedThought ? """{"type":"thinking","thinking":"Saved thought"},""" : "") +
                """{"type":"text","text":"Answer"}]}]}""");
            var final = Assert.Single(ParseHistoryPayload(json.RootElement).Messages);
            final.State = "final";
            bridge.RaiseChat(final);
            var timeline = snapshots[^1].Timelines["main"];
            Assert.Equal(expectedThought is null ? ["Answer"] : new[] { expectedThought, "Answer" },
                timeline.Entries.Select(entry => entry.Text));
            Assert.Equal(answerId, timeline.Entries[^1].Id);
            Assert.Null(timeline.ReasoningStream);
            Assert.False(timeline.TurnActive);
            Assert.All(timeline.Entries, entry => Assert.False(entry.IsStreaming));
        }
    }

    [Fact]
    public async Task PhasedSnapshots_ReconcileCumulativeBlocksAndMatchHistoryWithoutCrossingSessions()
    {
        const string prefix = """
            {"type":"text","text":"Checking","textSignature":"{\"v\":1,\"id\":\"c\",\"phase\":\"commentary\"}"},
            {"type":"tool_use","id":"call","name":"read_file","input":{"path":"file.txt"}},
            {"type":"tool_result","tool_use_id":"call","content":"literal output"},
            """;
        static ChatMessageInfo Snapshot(string parts, bool final)
        {
            using var json = JsonDocument.Parse("""
                {"messages":[{"role":"assistant","__openclaw":{"id":"m","runId":"r"},"content":[
                """ + parts + "]}]}");
            var message = Assert.Single(ParseHistoryPayload(json.RootElement).Messages);
            message.State = final ? "final" : "delta";
            return message;
        }
        var partial = Snapshot(prefix + """
            {"type":"text","text":"Ans","textSignature":"{\"v\":1,\"id\":\"a\",\"phase\":\"final_answer\"}"}
            """, false);
        var final = Snapshot(prefix + """
            {"type":"text","text":"Answer","textSignature":"{\"v\":1,\"id\":\"a\",\"phase\":\"final_answer\"}"}
            """, true);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
            bridge.RaiseChat(partial);
            var before = snapshots[^1].Timelines["main"].Entries;
            Assert.Equal(["Checking", "file.txt", "Ans"], before.Select(entry => entry.Text));
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "r"));
            bridge.RaiseChat(final);
            var live = snapshots[^1].Timelines["main"].Entries;
            Assert.Equal(["Checking", "file.txt", "Answer"], live.Select(entry => entry.Text));
            Assert.Equal(before.Select(entry => entry.Id), live.Select(entry => entry.Id));
            Assert.Equal("commentary", live[0].Presentation!.Phase);
            Assert.Equal("final_answer", live[2].Presentation!.Phase);
            Assert.Equal("r", live[1].ToolRunId);
            Assert.Equal(ChatToolCallStatus.Success, live[1].ToolResult);
            Assert.Equal("literal output", live[1].ToolOutput);
            Assert.All(live, entry => Assert.False(entry.IsStreaming));

            var late = Snapshot(prefix + """
                {"type":"text","text":"STALE","textSignature":"{\"v\":1,\"id\":\"a\",\"phase\":\"final_answer\"}"}
                """, false);
            bridge.RaiseChat(late);
            Assert.Equal("Answer", snapshots[^1].Timelines["main"].Entries[^1].Text);
            var other = Snapshot("""
                {"type":"text","text":"Other answer","textSignature":"{\"v\":1,\"id\":\"a\",\"phase\":\"final_answer\"}"}
                """, true);
            other.SessionKey = "other";
            bridge.RaiseChat(other);
            Assert.Equal("Answer", snapshots[^1].Timelines["main"].Entries[^1].Text);

            var (historyBridge, historyProvider, historySnapshots, _) = CreateProvider([MainSession()]);
            await using (historyProvider)
            {
                historyBridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
                {
                    SessionKey = "main", Messages = [final],
                });
                await historyProvider.LoadHistoryAsync("main");
                var history = historySnapshots[^1].Timelines["main"].Entries;
                Assert.Equal(["Checking", "file.txt", "Answer"], history.Select(entry => entry.Text));
                Assert.Equal("r", history[1].ToolRunId);
                Assert.Equal(ChatToolCallStatus.Success, history[1].ToolResult);
                Assert.Equal("commentary", history[0].Presentation!.Phase);
                Assert.Equal("final_answer", history[2].Presentation!.Phase);
            }
        }
    }

    [Fact]
    public async Task HandoffHistory_UsesRealCallPairingAndPublicAcknowledgmentAfterResume()
    {
        using var json = JsonDocument.Parse("""
            {"messages":[
              {"role":"assistant","__openclaw":{"runId":"r"},"content":[
                {"type":"text","text":"Starting"},
                {"type":"toolCall","id":"yield","name":"sessions_yield","arguments":{"context":"private"}}
              ]},
              {"role":"toolResult","toolCallId":"yield","toolName":"sessions_yield","__openclaw":{"runId":"r"},
                "details":{"status":"yielded","acknowledgment":"I will resume"}},
              {"role":"assistant","__openclaw":{"runId":"resumed"},"content":"Answer"}
            ]}
            """);
        var history = ParseHistoryPayload(json.RootElement);
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.HistoryBehavior = _ => Task.FromResult(history);
            await provider.LoadHistoryAsync("main");
            var entries = snapshots[^1].Timelines["main"].Entries;
            var tool = Assert.Single(entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall);
            Assert.Equal("I will resume", tool.ConfirmedHandoff!.Acknowledgment);
            Assert.Null(tool.ToolArgs);
            var rows = ChatToolActivityPresentation.Project(entries, "agent:a:dashboard:d", 0);
            Assert.All(rows, row => Assert.False(row.IsCompletedWork));
            Assert.Equal(["Starting", "I will resume", "Answer"], rows.Select(row => row.Entry!.Text));
        }
    }

    [Fact]
    public async Task LoadHistoryAsync_StructuredOrphanResult_SynthesizesCompletedTool()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "toolResult",
                    Text = "",
                    State = "final",
                    Ts = 1,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Result,
                            CallId = "missing-call",
                            ToolName = "exec",
                            Text = "output",
                        },
                    ],
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("output", entry.ToolOutput);
    }

    [Fact]
    public async Task LoadHistoryAsync_StructuredCallWithoutResult_IsInterrupted()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "assistant",
                    Text = "",
                    State = "final",
                    Ts = 1,
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "call-1",
                            ToolName = "exec",
                            Args = JsonSerializer.Deserialize<JsonElement>("""{"command":"sleep 30"}"""),
                        },
                    ],
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Interrupted, entry.ToolResult);
    }

    [Fact]
    public async Task LoadHistoryAsync_LiveToolStartedDuringRequest_RemainsCorrelated()
    {
        var pendingHistory = new TaskCompletionSource<ChatHistoryInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => pendingHistory.Task;
        await provider.LoadAsync();

        var historyLoad = provider.LoadHistoryAsync("main");
        bridge.RaiseAgent(MakeAgentEvent(
            "tool",
            """{"phase":"start","name":"exec","itemId":"live-call","args":{"command":"pwd"}}"""));

        pendingHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
        await historyLoad;

        var inProgress = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.InProgress, inProgress.ToolResult);

        bridge.RaiseAgent(MakeAgentEvent(
            "tool",
            """{"phase":"result","name":"exec","itemId":"live-call","result":{"content":"/workspace"}}"""));

        var completed = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Success, completed.ToolResult);
        Assert.Equal("/workspace", completed.ToolOutput);
    }

    private static ChatHistoryInfo PersistedExecHistory(string runId, string? result, long timestampMs = 0)
    {
        var resultRow = result is null ? "" : $$"""
            ,{"role":"toolResult","toolCallId":"call-1","toolName":"exec","timestamp":{{timestampMs}},
              "__openclaw":{"id":"{{runId}}-result","runId":"{{runId}}"},"content":"{{result}}"}
            """;
        using var json = JsonDocument.Parse($$$"""
            {"messages":[{"role":"assistant","timestamp":{{{timestampMs}}},"__openclaw":{"id":"{{{runId}}}-call","runId":"{{{runId}}}"},
              "content":[{"type":"toolCall","id":"call-1","name":"exec","arguments":{"command":"pwd"}}]}{{{resultRow}}}]}
            """);
        return ParseHistoryPayload(json.RootElement);
    }

    private static void RaiseExecTool(FakeBridge bridge, string runId, string? result = null, string callId = "call-1") =>
        bridge.RaiseAgent(MakeAgentEvent("tool", result is null
            ? $$$"""{"phase":"start","name":"exec","toolCallId":"{{{callId}}}","args":{"command":"pwd"}}"""
            : $$$"""{"phase":"result","name":"exec","toolCallId":"{{{callId}}}","result":{"content":"{{{result}}}"}}""",
            runId: runId));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadHistoryAsync_LiveToolMergesWithItsPersistedCall(bool authoritative)
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
            // Item frames carry the Gateway's title ("Exec pwd") but no arguments, so the live label
            // never matches the saved call's argument label ("pwd"), even within the time window.
            bridge.RaiseAgent(MakeAgentEvent("item", """{"itemId":"tool:call-1","toolCallId":"call-1","name":"exec","kind":"tool","phase":"start","title":"Exec pwd","status":"running","meta":"pwd","commandBearing":true}""", runId: "r"));
            bridge.RaiseAgent(MakeAgentEvent("item", """{"itemId":"tool:call-1","toolCallId":"call-1","name":"exec","kind":"tool","phase":"end","title":"Exec pwd","status":"completed","meta":"pwd","commandBearing":true}""", runId: "r"));
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "r"));
            bridge.HistoryBehavior = _ => Task.FromResult(
                PersistedExecHistory("r", "/workspace", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            await provider.LoadHistoryAsync("main", force: true, authoritative: authoritative);

            var tool = Assert.Single(snapshots[^1].Timelines["main"].Entries);
            Assert.Equal(ChatToolCallStatus.Success, tool.ToolResult);
            Assert.Equal("/workspace", tool.ToolOutput);
        }
    }

    [Fact]
    public async Task LoadHistoryAsync_RunningLiveToolOutlivesPersistedCallWithoutResult()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
            RaiseExecTool(bridge, "r");
            bridge.HistoryBehavior = _ => Task.FromResult(PersistedExecHistory("r", result: null));

            // The second reload starts from the merged row, which now carries its persisted message ID.
            for (var reload = 0; reload < 2; reload++)
            {
                await provider.LoadHistoryAsync("main", force: true, authoritative: true);
                var running = Assert.Single(snapshots[^1].Timelines["main"].Entries);
                Assert.Equal(ChatToolCallStatus.InProgress, running.ToolResult);
            }
            RaiseExecTool(bridge, "r", "/workspace");

            var completed = Assert.Single(snapshots[^1].Timelines["main"].Entries);
            Assert.Equal(ChatToolCallStatus.Success, completed.ToolResult);
            Assert.Equal("/workspace", completed.ToolOutput);
        }
    }

    [Fact]
    public async Task LoadHistoryAsync_CallIdReusedByLaterRunStaysSeparate()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r2"));
            RaiseExecTool(bridge, "r2");
            bridge.HistoryBehavior = _ => Task.FromResult(
                PersistedExecHistory("r1", "earlier", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            await provider.LoadHistoryAsync("main", force: true, authoritative: true);
            RaiseExecTool(bridge, "r2", "later");

            var tools = snapshots[^1].Timelines["main"].Entries;
            Assert.Equal(["r1", "r2"], tools.Select(tool => tool.ToolRunId));
            Assert.Equal(["earlier", "later"], tools.Select(tool => tool.ToolOutput));
            Assert.All(tools, tool => Assert.Equal(ChatToolCallStatus.Success, tool.ToolResult));
        }
    }

    [Fact]
    public async Task LoadHistoryAsync_SameLabelCallMissingFromHistoryStaysSeparate()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "r"));
            RaiseExecTool(bridge, "r");
            RaiseExecTool(bridge, "r", "/workspace");
            RaiseExecTool(bridge, "r", callId: "call-2");
            bridge.HistoryBehavior = _ => Task.FromResult(
                PersistedExecHistory("r", "/workspace", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            await provider.LoadHistoryAsync("main", force: true, authoritative: true);

            var tools = snapshots[^1].Timelines["main"].Entries;
            Assert.Equal(["call-1", "call-2"], tools.Select(tool => tool.ToolCallId));
        }
    }

    [Fact]
    public async Task LoadHistoryAsync_ToolRole_RendersAsDimStatusEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "tool", Text = "tool transcript note", State = "final", Ts = 1 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.Status, entry.Kind);
        Assert.Equal(ChatTone.Dim, entry.Tone);
        Assert.Equal("tool transcript note", entry.Text);
    }

    [Fact]
    public async Task LoadHistoryAsync_UnknownRole_FallsBackToVisibleAssistantEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "function", Text = "fallback text", State = "final", Ts = 1 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatTimelineItemKind.Assistant, entry.Kind);
        Assert.Equal("fallback text", entry.Text);
        Assert.False(timeline.TurnActive);
    }

    [Fact]
    public async Task LoadHistoryAsync_OutOfOrderTimestamps_AreSortedAscending()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            // Deliberately scrambled — provider must sort by Ts.
            Messages = new[]
            {
                new ChatMessageInfo { Role = "assistant", Text = "Last",  State = "final", Ts = 30 },
                new ChatMessageInfo { Role = "user",      Text = "First", State = "final", Ts = 10 },
                new ChatMessageInfo { Role = "assistant", Text = "Mid",   State = "final", Ts = 20 },
            }
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Equal(new[] { "First", "Mid", "Last" },
            timeline.Entries.Select(e => e.Text).ToArray());
    }

    [Fact]
    public async Task LoadHistoryAsync_IsIdempotent()
    {
        var calls = 0;
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => { calls++; return Task.FromResult(new ChatHistoryInfo { SessionKey = "main" }); };
        await provider.LoadAsync();

        await provider.LoadHistoryAsync("main");
        await provider.LoadHistoryAsync("main");
        await provider.LoadHistoryAsync("main");

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task LoadHistoryAsync_WhenRequestFails_PublishesFailureUntilExplicitRetry()
    {
        var calls = 0;
        var fail = true;
        var retries = new List<Func<Task>>();
        var (bridge, provider, snapshots, notifications) = CreateProvider(
            new[] { MainSession() },
            historyRetryScheduler: (_, _, retry) =>
            {
                retries.Add(retry);
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            if (fail)
                throw new InvalidOperationException("history down");

            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = new[]
                {
                    new ChatMessageInfo { Role = "assistant", Text = "recovered", State = "final", Ts = 1 },
                }
            });
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.LoadHistoryAsync("main");
        for (var retryIndex = 0; retryIndex < retries.Count; retryIndex++)
            await retries[retryIndex]();

        Assert.Equal(3, retries.Count);
        Assert.Contains(notifications, n =>
            n.Kind == ChatProviderNotificationKind.Error &&
            n.Message?.Contains("history down") == true);
        Assert.Contains("main", snapshots[^1].FailedHistoryThreads!);

        // The root requests non-forced history on every render; a failed thread
        // must wait for the visible Retry action instead of reloading in a loop.
        var failedCalls = calls;
        await provider.LoadHistoryAsync("main");
        Assert.Equal(failedCalls, calls);

        fail = false;
        await provider.RetryHistoryAsync("main");

        Assert.Equal(failedCalls + 1, calls);
        Assert.DoesNotContain("main", snapshots[^1].FailedHistoryThreads ?? new HashSet<string>());
        Assert.Contains(snapshots[^1].Timelines["main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "recovered");
    }

    [Fact]
    public async Task LoadHistoryAsync_FailureIsHiddenWhileDisconnectedAndClearedByReconnect()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => throw new InvalidOperationException("history down");
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Disconnected);

        // Disconnected failures are terminal immediately but not presented.
        await provider.LoadHistoryAsync("main");
        Assert.Empty(snapshots[^1].FailedHistoryThreads ?? new HashSet<string>());

        // Reconnect clears the block, so the root's next non-forced load runs.
        bridge.RaiseStatus(ConnectionStatus.Connected);
        Assert.DoesNotContain("main", snapshots[^1].FailedHistoryThreads ?? new HashSet<string>());
        var calls = 0;
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            return Task.FromResult(new ChatHistoryInfo { SessionKey = "main" });
        };
        await provider.LoadHistoryAsync("main");
        Assert.True(calls > 0);
    }

    [Fact]
    public async Task SendMessageAsync_DoesNotForwardSessionIdToGateway()
    {
        // The live gateway rejects `sessionId` at the chat.send root with
        // "unexpected property". The provider tracks sessionId from chat.history
        // for client-side correlation but must not forward it. (Gateway client
        // ignores the sessionId arg; bridge still receives it for future use.)
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "sess-uuid-7"
        });
        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");

        await provider.SendMessageAsync("main", "Ping");

        // The bridge surface still receives the sessionId for tests / future
        // protocol use, but the production gateway client drops it before
        // serializing the chat.send request.
        Assert.Equal("sess-uuid-7", bridge.SentSessionIds[0]);
    }

    [Fact]
    public async Task LoadHistoryAsync_PersistsSessionIdForFutureSends()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "sess-uuid-7"
        });
        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");

        await provider.SendMessageAsync("main", "Ping");

        Assert.Equal("sess-uuid-7", bridge.SentSessionIds[0]);
    }

    [Fact]
    public async Task SendMessageAsync_WithoutHistory_PassesNullSessionId()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        await provider.SendMessageAsync("main", "Ping");

        Assert.Null(bridge.SentSessionIds[0]);
    }

    // ── Iteration 3: tool result, abort marker, reconnect history, models ──

    [Fact]
    public async Task AgentEvent_ToolResult_ExtractsResultContent()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"powershell","args":{"command":"echo hi"}}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"powershell","result":{"content":"hi\n"}}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("hi\n", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_ToolResult_FallsBackToOutputField()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"grep","args":{"pattern":"foo"}}"""));
        // Some tools return output at data.output rather than data.result.content
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"grep","output":"line1\nline2"}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal("line1\nline2", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_CommandOutputThenToolResults_PreservesInformativeOutput()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"exec","toolCallId":"tool-1","args":{"command":"echo hi","workdir":"/workspace","yieldMs":1000}}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"exec","title":"exec run command echo hi","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"itemId":"command:tool-1","phase":"end","title":"exec","toolCallId":"tool-1","command":"echo hi","status":"completed","output":"hi\n","exitCode":0,"durationMs":10,"cwd":"/workspace"}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":false,"result":{"details":{"status":"completed","aggregated":"hi\n","exitCode":0,"durationMs":10,"cwd":"/workspace"}}}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":false,"result":{"exitCode":0,"durationMs":42}}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("hi\n", entry.ToolOutput);
        Assert.Equal("echo hi", entry.ToolArgs?["command"]?.GetValue<string>());
        Assert.False(entry.ToolArgs?.ContainsKey("workdir"));
        Assert.False(entry.ToolArgs?.ContainsKey("yieldMs"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("whitespace")]
    [InlineData("prefix-only")]
    public async Task AgentEvent_ItemWithoutUsableId_UsesLegacyFallbackAndPreservesOutput(string idCase)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        string ItemPayload(string phase)
        {
            var payload = new Dictionary<string, object?>
            {
                ["phase"] = phase,
                ["kind"] = "tool",
                ["title"] = "Tool"
            };
            if (idCase != "missing")
                payload["itemId"] = idCase switch
                {
                    "empty" => string.Empty,
                    "whitespace" => "   ",
                    _ => "tool:"
                };
            return JsonSerializer.Serialize(payload);
        }

        bridge.RaiseAgent(MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item", ItemPayload("start"), runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent(
            "command_output",
            """{"phase":"end","output":"legacy output"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item", ItemPayload("end"), runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent(
            "lifecycle",
            """{"phase":"end"}""",
            runId: "run-1"));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("legacy output", entry.ToolOutput);
        Assert.False(timeline.TurnActive);
    }

    [Fact]
    public async Task AgentEvent_ParentCommandAndOutput_NormalizeToSingleRow()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","itemId":"tool:tool-1","toolCallId":"tool-1","args":{"command":"powershell -NoProfile -Command Get-ChildItem"}}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","status":"running","itemId":"tool:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","status":"running","itemId":"command:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"system.run","toolCallId":"tool-1","result":"parent done"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"command","name":"system.run","status":"completed","itemId":"command:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","status":"completed","itemId":"command:tool-1","toolCallId":"tool-1","output":"file.txt"}""",
            runId: "run-1"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal("powershell -NoProfile -Command Get-ChildItem",
            entry.ToolArgs!["command"]!.GetValue<string>());
        Assert.Equal("file.txt", entry.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);

        var rows = ChatToolActivityPresentation.Project(snapshots[^1].Timelines["main"].Entries, "main", 1);
        var row = Assert.Single(rows);
        Assert.Same(entry, row.Entry);
    }

    [Fact]
    public async Task AgentEvent_ApplyPatchItem_PreservesCanonicalIdentity()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"apply_patch","title":"Tool","itemId":"tool:patch-1","toolCallId":"patch-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"patch","name":"apply_patch","title":"Tool","itemId":"patch:patch-1","toolCallId":"patch-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("patch",
            """{"itemId":"patch:patch-1","phase":"end","title":"apply patch","toolCallId":"patch-1","name":"apply_patch","added":["a.ts"],"modified":["b.ts"],"deleted":["c.ts"],"summary":"1 added, 1 modified, 1 deleted"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("Apply Patch", entry.ToolName);
        Assert.Equal("patch-1", entry.ToolCallId);
        Assert.Equal("1 added, 1 modified, 1 deleted", entry.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);

        var row = Assert.Single(ChatToolActivityPresentation.Project(
            snapshots[^1].Timelines["main"].Entries,
            "main",
            1));
        Assert.Same(entry, row.Entry);
    }

    [Fact]
    public async Task AgentEvent_CodexBareItemIdWithConcreteName_RendersWebFetch()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","title":"Tool","name":"web_fetch","itemId":"codex-bare-id"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("web_fetch", entry.ToolName);
        Assert.Equal("codex-bare-id", entry.ToolCallId);
        Assert.Equal(ChatToolCallStatus.InProgress, entry.ToolResult);
    }

    [Fact]
    public async Task AgentEvent_BlockedCommandAfterSuccess_UpgradesToError()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","status":"running","itemId":"tool:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Run command","status":"running","itemId":"command:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"system.run","toolCallId":"tool-1","result":"ready"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"command","name":"system.run","status":"blocked","summary":"Awaiting approval before command can run.","itemId":"command:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("Awaiting approval before command can run.", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_SameNameConcurrentCallsWithReversedOutputs_StayIsolated()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"run-1","args":{"command":"echo one"}}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"run-2","args":{"command":"echo two"}}"""));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","status":"completed","itemId":"command:run-2","toolCallId":"run-2","output":"two"}"""));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","status":"completed","itemId":"command:run-1","toolCallId":"run-1","output":"one"}"""));

        Assert.Collection(
            snapshots[^1].Timelines["main"].Entries,
            first =>
            {
                Assert.Equal("run-1", first.ToolCallId);
                Assert.Equal("one", first.ToolOutput);
                Assert.Equal("echo one", first.ToolArgs!["command"]!.GetValue<string>());
            },
            second =>
            {
                Assert.Equal("run-2", second.ToolCallId);
                Assert.Equal("two", second.ToolOutput);
                Assert.Equal("echo two", second.ToolArgs!["command"]!.GetValue<string>());
            });
    }

    [Theory]
    [InlineData("system.run", "command", "Get-Date")]
    [InlineData("browser.proxy", "url", "https://example.test")]
    [InlineData("canvas.navigate", "path", "/dashboard")]
    public async Task AgentEvent_ToolStream_PreservesKnownIdentityAndAllowlistedPreview(
        string toolName,
        string argName,
        string argValue)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        var json = JsonSerializer.Serialize(new
        {
            phase = "start",
            name = toolName,
            itemId = $"tool-{toolName}",
            args = new Dictionary<string, string> { [argName] = argValue }
        });

        bridge.RaiseAgent(MakeAgentEvent("tool", json));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(toolName, entry.ToolName);
        Assert.Equal(argValue, entry.ToolArgs![argName]!.GetValue<string>());
    }

    [Fact]
    public async Task AgentEvent_DisplayArgs_RedactsSecretsOmitsArbitraryJsonAndTruncates()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        var longPath = new string('p', 500);
        var json = JsonSerializer.Serialize(new
        {
            phase = "start",
            name = "system.run",
            itemId = "tool-1",
            args = new
            {
                command = "curl https://example.test --token abcdef1234567890ghij",
                path = longPath,
                environment = new { OPENCLAW_TOKEN = "must-not-render" },
                payload = new { arbitrary = "json-must-not-render" }
            }
        });

        bridge.RaiseAgent(MakeAgentEvent("tool", json));

        var args = Assert.Single(snapshots[^1].Timelines["main"].Entries).ToolArgs!;
        var command = args["command"]!.GetValue<string>();
        Assert.DoesNotContain("abcdef1234567890ghij", command, StringComparison.Ordinal);
        Assert.True(args["path"]!.GetValue<string>().Length <= NativeToolProjector.MaxDisplayValueChars);
        Assert.False(args.ContainsKey("environment"));
        Assert.False(args.ContainsKey("payload"));
        Assert.DoesNotContain("must-not-render", args.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("json-must-not-render", args.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentEvent_CommandChildWithBidiTitle_DoesNotOverrideExplicitParentIdentity()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        var child = JsonSerializer.Serialize(new
        {
            phase = "start",
            kind = "command",
            title = "Bash\u202Eevil",
            itemId = "command:tool-1",
            toolCallId = "tool-1"
        });
        bridge.RaiseAgent(MakeAgentEvent("item", child));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal(ChatToolIdentityStrength.Explicit, entry.ToolIdentityStrength);
    }

    [Theory]
    [InlineData("Delete Files")]
    [InlineData("Bash delete files")]
    [InlineData("bAsH")]
    [InlineData("APPLY_PATCH")]
    [InlineData("pwsh")]
    [InlineData("\u0412ash")]
    public async Task AgentEvent_CommandChildTitle_DoesNotOverrideExplicitParentIdentity(string title)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        var child = JsonSerializer.Serialize(new
        {
            phase = "start",
            kind = "command",
            title,
            toolCallId = "tool-1",
            itemId = "command:tool-1"
        });

        bridge.RaiseAgent(MakeAgentEvent("item", child));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal(ChatToolIdentityStrength.Explicit, entry.ToolIdentityStrength);
    }

    [Fact]
    public async Task AgentEvent_LateCompletedCommandAfterTurnEnd_RepairsInterruptedWithoutReactivation()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"tool-1","args":{"command":"Get-Date"}}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"update","kind":"command","name":"system.run","title":"Bash","meta":"running","itemId":"command:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

        Assert.Equal(
            ChatToolCallStatus.Interrupted,
            Assert.Single(snapshots[^1].Timelines["main"].Entries).ToolResult);

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"command","name":"system.run","status":"completed","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.False(timeline.TurnActive);
        Assert.Empty(timeline.ActiveToolCalls);
        Assert.Empty(timeline.PendingToolPresentations!);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal("Get-Date", entry.ToolArgs!["command"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("item", """{"phase":"end","kind":"command","status":"completed","toolCallId":"shared-tool"}""", ChatToolCallStatus.Success)]
    [InlineData("tool", """{"phase":"result","toolCallId":"shared-tool","result":"old result"}""", ChatToolCallStatus.Success)]
    [InlineData("tool", """{"phase":"error","toolCallId":"shared-tool","error":"old error"}""", ChatToolCallStatus.Error)]
    [InlineData("command_output", """{"phase":"end","status":"completed","toolCallId":"shared-tool","output":"old result"}""", ChatToolCallStatus.Success)]
    public async Task AgentEvent_RetainedToolCompletionRepairsOnlyOlderRunDuringNewerTurn(
        string stream, string data, ChatToolCallStatus expected)
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"shared-tool"}""", runId: "old-run"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));
        await provider.SendMessageAsync("main", "new question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"shared-tool"}""", runId: "new-run"));
        bridge.RaiseChat(AssistantDelta("New stream", "new-run"));
        var before = snapshots[^1].Timelines["main"];
        notifications.Clear();

        bridge.RaiseAgent(MakeAgentEvent(stream, data, runId: "old-run"));

        var after = snapshots[^1].Timelines["main"];
        Assert.Equal(expected, Assert.Single(after.Entries, entry => entry.ToolRunId == "old-run").ToolResult);
        Assert.Equal(before.Entries.Where(entry => entry.ToolRunId != "old-run"),
            after.Entries.Where(entry => entry.ToolRunId != "old-run"));
        Assert.Equal(before.ActiveToolCalls, after.ActiveToolCalls);
        Assert.Equal(before.PendingToolOutcomes, after.PendingToolOutcomes);
        Assert.Equal(before.ActiveToolCallId, after.ActiveToolCallId);
        Assert.Equal(before.ActiveAssistantId, after.ActiveAssistantId);
        Assert.True(after.TurnActive);
        Assert.Empty(notifications);
        bridge.RaiseChat(AssistantDelta("New stream continues", "new-run"));
        Assert.Equal("New stream continues",
            snapshots[^1].Timelines["main"].Entries.Single(entry => entry.Id == before.ActiveAssistantId).Text);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("expired")]
    [InlineData("unknown-tool")]
    [InlineData("missing-tool")]
    [InlineData("replayed-start")]
    [InlineData("reset")]
    public async Task AgentEvent_UnmatchedOldToolCannotMutateNewerTurn(string reason)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "old-run"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"old-tool"}""", runId: "old-run"));
        if (reason == "cancelled")
            await provider.StopResponseAsync("main");
        if (reason == "reset")
            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset", Ok = true, Key = "main",
            });
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "old-run"));
        if (reason == "expired")
        {
            for (var i = 0; i < 3; i++)
            {
                bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: $"intervening-{i}"));
                bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: $"intervening-{i}"));
            }
        }
        await provider.SendMessageAsync("main", "new question");
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "new-run"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"new-tool"}""", runId: "new-run"));
        bridge.RaiseChat(AssistantDelta("New stream", "new-run"));
        var before = snapshots[^1].Timelines["main"];
        var data = reason switch
        {
            "unknown-tool" => """{"phase":"result","toolCallId":"new-tool","result":"wrong run"}""",
            "missing-tool" => """{"phase":"result","result":"no identity"}""",
            "replayed-start" => """{"phase":"start","name":"system.run","toolCallId":"old-tool"}""",
            _ => """{"phase":"result","toolCallId":"old-tool","result":"late output"}""",
        };
        bridge.RaiseAgent(MakeAgentEvent("tool", data, runId: "old-run"));
        Assert.Equal(before, snapshots[^1].Timelines["main"]);
    }

    [Fact]
    public async Task StopResponseAsync_LateToolEndAfterLifecycleRemainsInterrupted()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent(
            "tool",
            """{"phase":"start","name":"system.run","toolCallId":"tool-1","args":{"command":"Get-Date"}}""",
            runId: "run-1"));

        await provider.StopResponseAsync("main");
        Assert.Equal(
            ChatToolCallStatus.Interrupted,
            Assert.Single(
                snapshots[^1].Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.ToolCall).ToolResult);

        bridge.RaiseAgent(MakeAgentEvent(
            "lifecycle",
            """{"phase":"end"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent(
            "item",
            """{"phase":"end","kind":"tool","name":"system.run","itemId":"tool:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));

        var entry = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            item => item.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal(ChatToolCallStatus.Interrupted, entry.ToolResult);
    }

    [Fact]
    public async Task StopResponseAsync_FailedAbortLateToolEndRepairsInterrupted()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.AbortBehavior = _ => throw new InvalidOperationException("Abort unavailable");
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent(
            "lifecycle",
            """{"phase":"start"}""",
            runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent(
            "tool",
            """{"phase":"start","name":"system.run","toolCallId":"tool-1","args":{"command":"Get-Date"}}""",
            runId: "run-1"));

        await provider.StopResponseAsync("main");
        Assert.Equal(
            ChatToolCallStatus.Interrupted,
            Assert.Single(
                snapshots[^1].Timelines["main"].Entries,
                entry => entry.Kind == ChatTimelineItemKind.ToolCall).ToolResult);

        bridge.RaiseAgent(MakeAgentEvent(
            "item",
            """{"phase":"end","kind":"tool","name":"system.run","itemId":"tool:tool-1","toolCallId":"tool-1"}""",
            runId: "run-1"));

        var entry = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            item => item.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
    }

    [Fact]
    public async Task AgentEvent_SameToolCallIdAcrossRunsCreatesDistinctRows()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","itemId":"command:tool-1","toolCallId":"tool-1","output":"first"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"apply_patch","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}""", runId: "run-2"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"patch","name":"apply_patch","title":"Apply Patch","itemId":"patch:tool-1","toolCallId":"tool-1"}""", runId: "run-2"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"apply_patch","toolCallId":"tool-1","result":"second"}""", runId: "run-2"));

        Assert.Collection(
            snapshots[^1].Timelines["main"].Entries,
            first =>
            {
                Assert.Equal("system.run", first.ToolName);
                Assert.Equal("first", first.ToolOutput);
                Assert.Equal("run-1", first.ToolRunId);
            },
            second =>
            {
                Assert.Equal("Apply Patch", second.ToolName);
                Assert.Equal("second", second.ToolOutput);
                Assert.Equal("run-2", second.ToolRunId);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentEvent_ChildBeforeTurnEndAndLateParentMaterializesTerminalNonActiveRow(bool resultAfterEnd)
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"update","kind":"command","name":"system.run","title":"Bash","meta":"src","itemId":"command:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));
        if (resultAfterEnd)
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","itemId":"command:tool-1","toolCallId":"tool-1","output":"ready"}""", runId: "run-1"));
        if (!resultAfterEnd)
            bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.False(timeline.TurnActive);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal("ready", entry.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
    }

    [Fact]
    public async Task AgentEvent_LateLegacyParentUpsertsResolvedCacheGeneration()
    {
        using var tempDir = new TempDirectory();
        var cachePath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var (bridge, provider, _, _) = CreateProvider(
            new[] { MainSession() },
            toolMetaCachePath: cachePath);
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));

        await provider.DisposeAsync();

        var cache = JsonSerializer.Deserialize<
            Dictionary<string, List<ChatMetadataStore.CachedToolMeta>>>(
                File.ReadAllText(cachePath));
        var entry = Assert.Single(Assert.Single(cache!).Value);
        Assert.Equal("tool-1", entry.ToolCallId);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal(1, entry.LegacyTurn);
    }

    [Fact]
    public async Task ConnectingTransition_InterruptsAndClearsToolReplayStateOnce()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}""", runId: "run-1"));

        bridge.RaiseStatus(ConnectionStatus.Connecting);

        var timeline = snapshots[^1].Timelines["main"];
        var tool = Assert.Single(
            timeline.Entries,
            entry => entry.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal(ChatToolCallStatus.Interrupted, tool.ToolResult);
        Assert.False(timeline.TurnActive);
        Assert.Empty(timeline.ActiveToolCalls);
        Assert.Empty(timeline.PendingToolPresentations!);
        Assert.Empty(timeline.PendingToolOutcomes!);

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        timeline = snapshots[^1].Timelines["main"];
        Assert.Empty(timeline.TerminalToolCorrelations!);
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var finalTimeline = snapshots[^1].Timelines["main"];
        Assert.Single(
            finalTimeline.Entries,
            entry => entry.Kind == ChatTimelineItemKind.ToolCall);
        Assert.False(finalTimeline.TurnActive);
    }

    [Fact]
    public async Task AgentEvent_ChildErrorTakesPrecedenceOverParentEndAndReplay()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"system.run","toolCallId":"tool-1","isError":true,"result":{"details":{"status":"error","error":"access denied"}}}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("access denied", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_ParentEndThenChildError_UpgradesTerminalOutcome()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"system.run","toolCallId":"tool-1","isError":true,"result":{"details":{"status":"error","error":"late failure"}}}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("late failure", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_CommandChildBeforeParent_DrainsIdentityAndPendingOutput()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","itemId":"command:tool-1","toolCallId":"tool-1","output":"12:00"}"""));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal("12:00", entry.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
    }

    [Fact]
    public async Task AgentEvent_MultipleDuplicateChildrenAndLateOutput_KeepSingleCorrelatedRow()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"tool-1","args":{"command":"Get-Date"}}"""));
        var parent = MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}""");
        var bashChild = MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}""");
        bridge.RaiseAgent(parent);
        bridge.RaiseAgent(parent);
        bridge.RaiseAgent(bashChild);
        bridge.RaiseAgent(bashChild);
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","itemId":"command:tool-1","toolCallId":"tool-1","output":"done"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("system.run", entry.ToolName);
        Assert.Equal("Get-Date", entry.ToolArgs!["command"]!.GetValue<string>());
        Assert.Equal("done", entry.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
    }

    [Fact]
    public async Task AgentEvent_ToolCorrelation_IsIsolatedBySession()
    {
        var sessions = new[]
        {
            MainSession(),
            new SessionInfo { Key = "other", DisplayName = "Other", Status = "active" }
        };
        var (bridge, provider, snapshots, _) = CreateProvider(sessions);
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}""",
            sessionKey: "main"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}""",
            sessionKey: "other"));

        var snapshot = snapshots[^1];
        Assert.Equal("system.run", Assert.Single(snapshot.Timelines["other"].Entries).ToolName);
        Assert.Empty(snapshot.Timelines["main"].Entries);
    }

    [Fact]
    public async Task LoadHistoryAsync_CachedSpecificIdentityAndArgs_MatchLiveProjection()
    {
        using var tempDir = new TempDirectory();
        var cachePath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var (liveBridge, liveProvider, liveSnapshots, _) = CreateProvider(
            new[] { MainSession() },
            toolMetaCachePath: cachePath);
        liveBridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1"
        });
        await liveProvider.LoadAsync();
        await liveProvider.LoadHistoryAsync("main");
        liveBridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"system.run","toolCallId":"tool-1","args":{"command":"Get-Date"}}"""));
        liveBridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"tool","name":"system.run","title":"Tool","itemId":"tool:tool-1","toolCallId":"tool-1"}"""));
        liveBridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"start","kind":"command","name":"system.run","title":"Bash","itemId":"command:tool-1","toolCallId":"tool-1"}"""));
        var liveEntry = Assert.Single(liveSnapshots[^1].Timelines["main"].Entries);
        await liveProvider.DisposeAsync();

        var (historyBridge, historyProvider, historySnapshots, _) = CreateProvider(
            new[] { MainSession() },
            toolMetaCachePath: cachePath);
        historyBridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            SessionId = "session-1",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "toolresult",
                    Text = "12:00",
                    Ts = 1000
                }
            ]
        });
        await historyProvider.LoadAsync();
        await historyProvider.LoadHistoryAsync("main");

        var historyEntry = Assert.Single(historySnapshots[^1].Timelines["main"].Entries);
        Assert.Equal(liveEntry.ToolName, historyEntry.ToolName);
        Assert.Equal(
            liveEntry.ToolArgs!["command"]!.GetValue<string>(),
            historyEntry.ToolArgs!["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task AgentEvent_ToolResultIsError_ExtractsCoreErrorDetails()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"web_fetch","toolCallId":"tool-1","args":{"url":"https://example"}}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"web_fetch","toolCallId":"tool-1","isError":true,"result":{"details":{"status":"error","error":"timeout after 30s","gatewayCode":"UNAVAILABLE"}}}"""));

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("timeout after 30s", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_ToolResultIsError_PrefersSafeToolErrorSummary()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"exec","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":true,"toolErrorSummary":"Invalid arguments: command is required.","result":{"details":{"status":"error","error":"raw validator secret sk-test-must-not-render"}}}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("Invalid arguments: command is required.", entry.ToolOutput);
        Assert.DoesNotContain("sk-test-must-not-render", entry.ToolOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentEvent_ToolSafeErrorSummary_SurvivesLaterFailedItemAndCommandOutput()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"exec","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":true,"toolErrorSummary":"Invalid arguments: command is required.","result":{"details":{"status":"error","error":"validator secret result-must-not-render"}}}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"tool","name":"exec","status":"failed","itemId":"tool:tool-1","toolCallId":"tool-1","error":"parent secret must-not-render"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"command","name":"exec","status":"failed","itemId":"command:tool-1","toolCallId":"tool-1","stderr":"command secret must-not-render"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","status":"failed","itemId":"command:tool-1","toolCallId":"tool-1","stderr":"output secret must-not-render"}""", runId: "run-1"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("Invalid arguments: command is required.", entry.ToolOutput);
        Assert.DoesNotContain("must-not-render", entry.ToolOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentEvent_ToolSafeErrorSummary_ConvergesAcrossReversedAndDuplicateErrors()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"exec","toolCallId":"tool-1"}""", runId: "run-1"));
        for (var index = 0; index < 2; index++)
        {
            bridge.RaiseAgent(MakeAgentEvent("command_output",
                """{"phase":"end","status":"failed","itemId":"command:tool-1","toolCallId":"tool-1","stderr":"early secret must-not-render"}""", runId: "run-1"));
        }
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":true,"toolErrorSummary":"Invalid arguments.","result":{"details":{"error":"validator secret must-not-render"}}}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":true,"toolErrorSummary":"Invalid arguments: command is required.","result":{"details":{"error":"validator secret must-not-render"}}}""", runId: "run-1"));
        for (var index = 0; index < 2; index++)
        {
            bridge.RaiseAgent(MakeAgentEvent("item",
                """{"phase":"end","kind":"command","name":"exec","status":"failed","itemId":"command:tool-1","toolCallId":"tool-1","error":"late secret must-not-render"}""", runId: "run-1"));
        }

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("Invalid arguments: command is required.", entry.ToolOutput);
        Assert.DoesNotContain("must-not-render", entry.ToolOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentEvent_ToolErrorWithoutSafeSummary_PreservesLatestErrorFallback()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"exec","toolCallId":"tool-1"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":true,"result":{"details":{"error":"initial failure"}}}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("item",
            """{"phase":"end","kind":"command","name":"exec","status":"failed","itemId":"command:tool-1","toolCallId":"tool-1","error":"later command failure"}""", runId: "run-1"));
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            """{"phase":"end","status":"failed","itemId":"command:tool-1","toolCallId":"tool-1","stderr":"latest stderr failure"}""", runId: "run-1"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("latest stderr failure", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_ToolResultSuccess_IgnoresStickyToolErrorSummary()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"exec","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"result","name":"exec","toolCallId":"tool-1","isError":false,"toolErrorSummary":"Stale validation failure","result":"normal output"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("normal output", entry.ToolOutput);
        Assert.DoesNotContain("Stale validation failure", entry.ToolOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentEvent_ToolResultContentArray_JoinsOnlyTypedTextBlocks()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"read","toolCallId":"tool-1","args":{"path":"/tmp/output.txt"}}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """
            {"phase":"result","name":"read","toolCallId":"tool-1","isError":false,"result":{"content":[{"type":"text","text":" line one "},{"type":"image","text":"must-not-render"},{"type":"custom","text":"must-not-render"},{"type":"text","text":"line two"}]}}
            """));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal(" line one \nline two", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_ToolResultIsError_ExplicitErrorPrecedesPartialOutputAndIsBounded()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        var explicitError = new string('e', 300 * 1024);

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"exec","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool", JsonSerializer.Serialize(new
        {
            phase = "result",
            name = "exec",
            toolCallId = "tool-1",
            isError = true,
            result = new { details = new { status = "failed", aggregated = "partial output" } },
            output = "partial output",
            error = explicitError
        })));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.DoesNotContain("partial output", entry.ToolOutput, StringComparison.Ordinal);
        Assert.StartsWith(new string('e', 100), entry.ToolOutput, StringComparison.Ordinal);
        Assert.EndsWith("bytes truncated]", entry.ToolOutput, StringComparison.Ordinal);
        Assert.True(entry.ToolOutput!.Length < explicitError.Length);
    }

    [Fact]
    public async Task AgentEvent_ToolPhaseError_RemainsCompatible()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"web_fetch","toolCallId":"tool-1"}"""));
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"error","name":"web_fetch","toolCallId":"tool-1","error":"legacy timeout"}"""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("legacy timeout", entry.ToolOutput);
    }

    [Fact]
    public async Task AgentEvent_ToolResult_TruncatesVeryLargeOutput()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        var huge = new string('x', 300 * 1024);
        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"read","args":{"path":"/big.txt"}}"""));
        var resultJson = "{\"phase\":\"result\",\"name\":\"read\",\"result\":{\"content\":\"" + huge + "\"}}";
        bridge.RaiseAgent(MakeAgentEvent("tool", resultJson));

        var entry = snapshots[^1].Timelines["main"].Entries[0];
        Assert.NotNull(entry.ToolOutput);
        Assert.True(entry.ToolOutput!.Length < huge.Length, "expected truncation");
        Assert.EndsWith("bytes truncated]", entry.ToolOutput);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(entry.ToolOutput) <= OpenClawChatDataProvider.MaxEntryTextBytes);
    }

    [Fact]
    public async Task StopResponseAsync_DuringActiveTurn_AppendsAbortMarker()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run-1"));
        bridge.RaiseChat(AssistantDelta("partial answer", "run-1"));
        snapshots.Clear();

        await provider.StopResponseAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Text.Equals("Aborted", StringComparison.OrdinalIgnoreCase) &&
            e.Tone == ChatTone.Warning);
        Assert.False(timeline.TurnActive);
        Assert.Contains("partial answer", timeline.Entries.Select(e => e.Text));
    }

    [Fact]
    public async Task StopResponseAsync_WithoutActiveTurn_DoesNotAppendAbortMarker()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.StopResponseAsync("main");

        // Either no snapshot or snapshot timeline has no Status="Aborted".
        if (snapshots.Count > 0)
        {
            var timeline = snapshots[^1].Timelines["main"];
            Assert.DoesNotContain(timeline.Entries, e =>
                e.Kind == ChatTimelineItemKind.Status &&
                e.Text.Equals("Aborted", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Reconnect_AfterDisconnect_ReloadsOnlyExplicitlyRequestedThread()
    {
        var historyRequested = new List<string?>();
        var sessions = new[]
        {
            MainSession(),
            new SessionInfo { Key = "agent:main:secondary", DisplayName = "Secondary" },
        };
        var (bridge, provider, _, _) = CreateProvider(sessions);
        bridge.HistoryBehavior = key =>
        {
            historyRequested.Add(key);
            return Task.FromResult(new ChatHistoryInfo { SessionKey = key ?? "" });
        };

        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");
        await provider.LoadHistoryAsync("agent:main:secondary");
        Assert.Equal(new[] { "main", "agent:main:secondary" }, historyRequested);

        historyRequested.Clear();
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);

        Assert.Empty(historyRequested);

        await provider.LoadHistoryAsync("main");

        Assert.Equal(new[] { "main" }, historyRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnect_CachedEmptyHistoryIsNotCurrentUntilFreshGenerationCommits(bool freshHistoryHasMessages)
    {
        var staleHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyCalls = 0;
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var ownedProvider = provider;
        bridge.MainSessionKey = "main";
        bridge.HasHandshakeSnapshot = true;
        bridge.HistoryBehavior = _ => (++historyCalls) switch
        {
            1 => Task.FromResult(new ChatHistoryInfo { SessionKey = "main" }),
            2 => staleHistory.Task,
            _ => freshHistory.Task,
        };
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");

        var cached = snapshots[^1];
        Assert.True(cached.Timelines["main"].HistoryLoaded);
        Assert.Empty(cached.Timelines["main"].Entries);
        Assert.Contains("main", cached.CurrentHistoryThreads!);
        var cachedRevision = cached.HistoryRevisions!["main"];

        var staleLoad = provider.LoadHistoryAsync("main", force: true);
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        Assert.Empty(snapshots[^1].CurrentHistoryThreads!);
        Assert.True(snapshots[^1].Timelines["main"].HistoryLoaded);

        bridge.RaiseStatus(ConnectionStatus.Connected);
        var reconnected = snapshots[^1];
        Assert.Empty(reconnected.CurrentHistoryThreads!);
        Assert.True(reconnected.Timelines["main"].HistoryLoaded);
        Assert.Empty(reconnected.Timelines["main"].Entries);
        Assert.Equal(cachedRevision, reconnected.HistoryRevisions!["main"]);
        Assert.Contains("main", cached.CurrentHistoryThreads!);

        var freshLoad = provider.LoadHistoryAsync("main");
        Assert.Equal(3, historyCalls);
        Assert.False(freshLoad.IsCompleted);
        Assert.Empty(snapshots[^1].CurrentHistoryThreads!);
        Assert.True(snapshots[^1].Timelines["main"].HistoryLoaded);
        Assert.Empty(snapshots[^1].Timelines["main"].Entries);

        staleHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
        await staleLoad.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(snapshots[^1].CurrentHistoryThreads!);
        Assert.Equal(cachedRevision, snapshots[^1].HistoryRevisions!["main"]);

        freshHistory.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = freshHistoryHasMessages
                ? [new ChatMessageInfo { Role = "assistant", Text = "fresh", Ts = 2 }]
                : [],
        });
        await freshLoad.WaitAsync(TimeSpan.FromSeconds(5));

        var committed = snapshots[^1];
        Assert.Contains("main", committed.CurrentHistoryThreads!);
        Assert.True(committed.Timelines["main"].HistoryLoaded);
        Assert.Equal(cachedRevision + 1, committed.HistoryRevisions!["main"]);
        if (freshHistoryHasMessages)
            Assert.Equal("fresh", Assert.Single(committed.Timelines["main"].Entries).Text);
        else
            Assert.Empty(committed.Timelines["main"].Entries);
        Assert.Empty(reconnected.CurrentHistoryThreads!);
        Assert.Empty(cached.Timelines["main"].Entries);
    }

    [Fact]
    public async Task Reconnect_FromConnectingToConnected_DoesNotReload()
    {
        // The "just reconnected" condition should only fire on a transition
        // from a non-Connected state to Connected — not on the initial
        // Connecting → Connected boot sequence.
        var historyCalls = 0;
        var bridge = new FakeBridge { Sessions = new[] { MainSession() }, CurrentStatus = ConnectionStatus.Connected };
        var provider = new OpenClawChatDataProvider(bridge);
        bridge.HistoryBehavior = _ => { historyCalls++; return Task.FromResult(new ChatHistoryInfo { SessionKey = "main" }); };
        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");
        Assert.Equal(1, historyCalls);

        // Already Connected → setting Connected again is a no-op.
        bridge.RaiseStatus(ConnectionStatus.Connected);

        Assert.Equal(1, historyCalls);
    }

    [Fact]
    public async Task Reconnect_IgnoresHistoryResponseFromPreviousConnection()
    {
        using var activities = new ChatActivityCollector();
        var staleHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyCalls = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => ++historyCalls == 1 ? staleHistory.Task : freshHistory.Task;

        await provider.LoadAsync();
        var staleLoad = provider.LoadHistoryAsync("main");
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var freshLoad = provider.LoadHistoryAsync("main");

        staleHistory.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "stale", Ts = 1 } },
        });
        await staleLoad;

        // The stale request's finally block must not clear the newer request's
        // in-flight marker and allow a duplicate request.
        await provider.LoadHistoryAsync("main");
        Assert.Equal(2, historyCalls);

        freshHistory.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "fresh", Ts = 2 } },
        });
        await freshLoad;

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, entry => entry.Text == "fresh");
        Assert.DoesNotContain(timeline.Entries, entry => entry.Text == "stale");

        var historySpans = activities.Stopped
            .Where(activity => activity.OperationName == ChatTelemetryTracker.HistoryLoadSpanName)
            .ToArray();
        Assert.Equal(2, historySpans.Length);
        Assert.Single(historySpans, activity =>
            Equals("canceled", activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())));
        Assert.Single(historySpans, activity =>
            Equals("success", activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())));
        Assert.All(historySpans, activity =>
            Assert.Equal("initial", activity.GetTagItem(OpenClawTelemetryTagKey.Source.ToTelemetryName())));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LoadHistoryAsync_ConcurrentCallsIssueOneRequestPerSessionGeneration()
    {
        var firstHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyCalls = 0;
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => ++historyCalls == 1 ? firstHistory.Task : secondHistory.Task;

        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var firstLoad = provider.LoadHistoryAsync("main");
        await provider.LoadHistoryAsync("main");
        Assert.Equal(1, historyCalls);

        firstHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
        await firstLoad;
        await provider.LoadHistoryAsync("main");
        Assert.Equal(1, historyCalls);

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var secondLoad = provider.LoadHistoryAsync("main");
        await provider.LoadHistoryAsync("main");
        Assert.Equal(2, historyCalls);

        secondHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
        await secondLoad;
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LoadHistoryAsync_ConcurrentSessionsCompleteIndependently()
    {
        var mainHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondaryHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string?>();
        var sessions = new[]
        {
            MainSession(),
            new SessionInfo { Key = "agent:main:secondary", DisplayName = "Secondary" },
        };
        var (bridge, provider, snapshots, _) = CreateProvider(sessions);
        bridge.HistoryBehavior = key =>
        {
            calls.Add(key);
            return key == "main" ? mainHistory.Task : secondaryHistory.Task;
        };

        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        var mainLoad = provider.LoadHistoryAsync("main");
        var secondaryLoad = provider.LoadHistoryAsync("agent:main:secondary");
        secondaryHistory.SetResult(new ChatHistoryInfo
        {
            SessionKey = "agent:main:secondary",
            Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "secondary", Ts = 2 } },
        });
        await secondaryLoad;
        mainHistory.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "main", Ts = 1 } },
        });
        await mainLoad;

        Assert.Equal(new[] { "main", "agent:main:secondary" }, calls);
        var snapshot = snapshots[^1];
        Assert.Contains(snapshot.Timelines["main"].Entries, entry => entry.Text == "main");
        Assert.Contains(snapshot.Timelines["agent:main:secondary"].Entries, entry => entry.Text == "secondary");
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Disconnect_CancelsInFlightHistoryWithoutPublishingStaleContent()
    {
        using var activities = new ChatActivityCollector();
        var pendingHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => pendingHistory.Task;

        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        var load = provider.LoadHistoryAsync("main");
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        await load.WaitAsync(TimeSpan.FromSeconds(1));

        pendingHistory.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "stale", Ts = 1 } },
        });
        await Task.Yield();

        Assert.DoesNotContain(snapshots, snapshot =>
            snapshot.Timelines["main"].Entries.Any(entry => entry.Text == "stale"));
        Assert.Empty(notifications);
        var history = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.HistoryLoadSpanName);
        Assert.Equal("canceled", history.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Null(history.GetTagItem(OpenClawTelemetryTagKey.ErrorType.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Disconnect_ClearsHistoryOwnershipForLaterExplicitLoad()
    {
        var pendingHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            return calls == 1
                ? pendingHistory.Task
                : Task.FromResult(new ChatHistoryInfo
                {
                    SessionKey = "main",
                    Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "later", Ts = 2 } },
                });
        };

        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        var firstLoad = provider.LoadHistoryAsync("main");
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        await firstLoad.WaitAsync(TimeSpan.FromSeconds(1));

        await provider.LoadHistoryAsync("main").WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(2, calls);
        Assert.Empty(notifications);
        Assert.Contains(snapshots, snapshot =>
            snapshot.Timelines["main"].Entries.Any(entry => entry.Text == "later"));
        pendingHistory.SetResult(new ChatHistoryInfo { SessionKey = "main" });
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Disconnect_QueuedHistoryDeliveryCannotSupersedeLatestStatusDrain()
    {
        var deliveries = new List<Action>();
        var bridge = new FakeBridge
        {
            Sessions = new[] { MainSession() },
            CurrentStatus = ConnectionStatus.Connected,
            HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "loaded", Ts = 1 } },
            }),
        };
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action => deliveries.Add(action),
            toolMetaCacheFilePath: Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "tool-metadata.json"));
        var snapshots = new List<ChatDataSnapshot>();
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);

        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");
        Assert.Single(deliveries);

        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        Assert.Equal(2, deliveries.Count);

        // The first callback is history commit work, not a snapshot drain. It
        // observes the advanced connection generation and drops its stale result.
        // The second callback is the coalesced snapshot drain.
        deliveries[0]();
        deliveries[1]();

        var snapshot = Assert.Single(snapshots);
        Assert.Equal(ConnectionStatus.Disconnected.ToString(), snapshot.ConnectionStatus);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task ModelsListUpdated_PopulatesAvailableModelsInSnapshot()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseModels(new ModelsListInfo
        {
            Models = new List<ModelInfo>
            {
                new() { Id = "gpt-5.4", Name = "GPT-5.4" },
                new() { Id = "claude-sonnet-4.6", Name = "Claude Sonnet 4.6" },
                new() { Id = "ollama-only-id" }
            }
        });

        Assert.Equal(
            new[] { "gpt-5.4", "claude-sonnet-4.6", "ollama-only-id" },
            snapshots[^1].AvailableModels);
    }

    [Fact]
    public async Task SessionScopedModelCatalog_RequestDoesNotMutateSharedProviderSnapshot()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[]
        {
            new SessionInfo { Key = "agent:main:main", IsMain = true, DisplayName = "Main" },
            new SessionInfo { Key = "agent:research:worker", DisplayName = "Worker" },
        });
        bridge.SupportsSessionScopedModelCatalog = true;
        bridge.SessionModelsBehavior = _ => Task.FromResult<ModelsListInfo?>(new ModelsListInfo
        {
            Models = [new ModelInfo { Id = "worker-local", Name = "Worker local" }],
        });
        bridge.RaiseModels(new ModelsListInfo
        {
            Models = [new ModelInfo { Id = "gateway-only", Name = "Gateway only" }],
        });

        var models = await provider.RequestSessionModelsListAsync("agent:research:worker");
        bridge.RaiseModelCatalogInvalidated();
        bridge.RaiseStatus(ConnectionStatus.Connecting);

        Assert.True(provider.SupportsSessionScopedModelCatalog);
        Assert.Equal(2, provider.ModelCatalogRevision);
        Assert.Equal(["agent:research:worker"], bridge.RequestedSessionModelKeys);
        Assert.Equal("worker-local", Assert.Single(models!.Models).Id);
        Assert.Equal(["gateway-only"], snapshots[^1].AvailableModels);
    }

    [Fact]
    public async Task PluginCapabilityUpdate_RefreshesProviderSnapshotForLiveReaderDescriptors()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaisePluginCapabilitiesUpdated();

        Assert.Single(snapshots);
    }

    [Fact]
    public async Task ModelsListUpdated_KeepsExplicitlyUnconfiguredModelsDisabled()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseModels(new ModelsListInfo
        {
            Models = new List<ModelInfo>
            {
                new() { Id = "gpt-5.4", IsConfigured = true, HasConfiguredFlag = true },
                new() { Id = "gpt-5.5", IsConfigured = false, HasConfiguredFlag = true },
                new() { Id = "needs-auth", IsConfigured = false, HasConfiguredFlag = true, RequiresAuth = true },
                new() { Id = "legacy-gateway-model" }
            }
        });

        Assert.Equal(
            new[] { "gpt-5.4", "needs-auth", "legacy-gateway-model" },
            snapshots[^1].AvailableModels);
        Assert.False(snapshots[^1].ModelChoices!.Single(c => c.Id == "gpt-5.5").IsSelectable);
        Assert.True(snapshots[^1].ModelChoices!.Single(c => c.Id == "needs-auth").IsSelectable);
    }
    [Fact]
    public async Task ModelsListUpdated_DedupesDisplayNames()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseModels(new ModelsListInfo
        {
            Models = new List<ModelInfo>
            {
                new() { Id = "gpt-5.4", Name = "GPT-5.4" },
                new() { Id = "gpt-5.4-mirror", Name = "GPT-5.4" },
            }
        });

        // IDs are distinct ("gpt-5.4" vs "gpt-5.4-mirror"), so both appear.
        Assert.Equal(2, snapshots[^1].AvailableModels.Length);
        Assert.Equal("gpt-5.4", snapshots[^1].AvailableModels[0]);
        Assert.Equal("gpt-5.4-mirror", snapshots[^1].AvailableModels[1]);
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_PopulatesCatalogInSnapshot()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.CommandCatalogResult = new CommandCatalog
        {
            IsSupported = true,
            Commands = new[]
            {
                new GatewayCommand { Name = "clear", NativeName = "/clear", Category = "Session" },
                new GatewayCommand { Name = "model", NativeName = "/model", Category = "Session", AcceptsArgs = true },
            }
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.EnsureCommandCatalogAsync();

        var snap = snapshots[^1];
        Assert.True(snap.CommandsSupported);
        Assert.NotNull(snap.AvailableCommands);
        Assert.Equal(2, snap.AvailableCommands!.Count);
        Assert.Contains(snap.AvailableCommands, c => c.Name == "clear");
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_RequestsTextScopeAndExcludesNativeOnlyCommands()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        var mixedCatalog = new CommandCatalog
        {
            IsSupported = true,
            Commands = new[]
            {
                new GatewayCommand { Name = "open-native-panel", NativeName = "open-native-panel", Scope = "native" },
                new GatewayCommand { Name = "review", NativeName = "/review", Scope = "text" },
                new GatewayCommand { Name = "model", NativeName = "/model", Scope = "both" },
            }
        };
        bridge.ListCommandsBehavior = query => Task.FromResult(new CommandCatalog
        {
            IsSupported = mixedCatalog.IsSupported,
            Commands = mixedCatalog.Commands.Where(c => query?.Matches(c) ?? true).ToArray(),
        });
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.EnsureCommandCatalogAsync();

        Assert.NotNull(bridge.LastListCommandsQuery);
        Assert.Equal("text", bridge.LastListCommandsQuery!.Scope);
        var commands = snapshots[^1].AvailableCommands!;
        Assert.DoesNotContain(commands, c => c.Name == "open-native-panel");
        Assert.Contains(commands, c => c.Name == "review");
        Assert.Contains(commands, c => c.Name == "model");
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_Unsupported_FlipsSupportedFlag()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.CommandCatalogResult = new CommandCatalog { IsSupported = false };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.EnsureCommandCatalogAsync();

        var snap = snapshots[^1];
        // The UI renders the "unsupported" state from this flag.
        Assert.False(snap.CommandsSupported);
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_Exception_PublishesUnsupportedFallback()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.ListCommandsBehavior = _ => Task.FromException<CommandCatalog>(
            new InvalidOperationException("catalog unavailable"));
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.EnsureCommandCatalogAsync();

        var snap = snapshots[^1];
        Assert.False(snap.CommandsSupported);
        Assert.NotNull(snap.AvailableCommands);
        Assert.Empty(snap.AvailableCommands!);

        await provider.EnsureCommandCatalogAsync();
        // The fallback is cached for this connection so reopening the menu does
        // not retry immediately and put the composer back into "loading".
        Assert.Equal(1, bridge.ListCommandsCallCount);
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_NotConnected_DoesNotFetch()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.CommandCatalogResult = new CommandCatalog { IsSupported = true };
        await provider.LoadAsync();
        // Provider starts Disconnected (FakeBridge default).

        await provider.EnsureCommandCatalogAsync();

        // The command catalog is a property of the live connection; no fetch
        // should be issued while disconnected.
        Assert.Equal(0, bridge.ListCommandsCallCount);
    }

    [Fact]
    public async Task CommandCatalog_NullBeforeFetch_ThenEmptyNonNullWhenLoadedEmpty()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.CommandCatalogResult = new CommandCatalog { IsSupported = true };

        // Before any commands.list fetch the catalog is null so the UI can
        // distinguish "still loading" from "loaded but empty".
        var initial = await provider.LoadAsync();
        Assert.Null(initial.AvailableCommands);

        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.EnsureCommandCatalogAsync();

        var snap = snapshots[^1];
        Assert.True(snap.CommandsSupported);
        Assert.NotNull(snap.AvailableCommands);
        Assert.Empty(snap.AvailableCommands!);
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_FetchesOnceThenReusesCache()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.CommandCatalogResult = new CommandCatalog
        {
            IsSupported = true,
            Commands = new[] { new GatewayCommand { Name = "clear", NativeName = "/clear" } }
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.EnsureCommandCatalogAsync();
        await provider.EnsureCommandCatalogAsync();

        // The catalog is cached after the first successful fetch; a second
        // palette-open does not re-hit commands.list.
        Assert.Equal(1, bridge.ListCommandsCallCount);
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_RefetchesAfterReconnect()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.CommandCatalogResult = new CommandCatalog
        {
            IsSupported = true,
            Commands = new[] { new GatewayCommand { Name = "clear", NativeName = "/clear" } }
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.EnsureCommandCatalogAsync();
        Assert.Equal(1, bridge.ListCommandsCallCount);

        // Leaving Connected clears the cached catalog; the next palette-open
        // re-fetches it.
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.EnsureCommandCatalogAsync();
        Assert.Equal(2, bridge.ListCommandsCallCount);
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_DisconnectDuringFetch_DiscardsLateResult()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });

        // Gate the fetch so we can disconnect while it is in flight.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.ListCommandsBehavior = async _ =>
        {
            await release.Task;
            return new CommandCatalog
            {
                IsSupported = true,
                Commands = new[] { new GatewayCommand { Name = "stale", NativeName = "/stale" } }
            };
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var fetch = provider.EnsureCommandCatalogAsync();

        // Disconnect while the fetch is still awaiting — this bumps the epoch.
        bridge.RaiseStatus(ConnectionStatus.Disconnected);

        // Now let the in-flight fetch complete; its result must be discarded.
        release.SetResult(true);
        await fetch;

        var snapshots2 = new List<ChatDataSnapshot>();
        provider.Changed += (_, e) => snapshots2.Add(e.Snapshot);
        // Reconnect and fetch fresh — the stale "/stale" catalog must not appear.
        bridge.ListCommandsBehavior = null;
        bridge.CommandCatalogResult = new CommandCatalog
        {
            IsSupported = true,
            Commands = new[] { new GatewayCommand { Name = "fresh", NativeName = "/fresh" } }
        };
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.EnsureCommandCatalogAsync();

        var snap = snapshots2[^1];
        Assert.NotNull(snap.AvailableCommands);
        Assert.Single(snap.AvailableCommands!);
        Assert.Equal("fresh", snap.AvailableCommands![0].Name);
    }

    [Fact]
    public async Task EnsureCommandCatalogAsync_DisconnectBeforeDelivery_DropsStaleCommandSnapshot()
    {
        var bridge = new FakeBridge
        {
            Sessions = new[] { MainSession() },
            CurrentStatus = ConnectionStatus.Connected,
            CommandCatalogResult = new CommandCatalog
            {
                IsSupported = true,
                Commands = new[] { new GatewayCommand { Name = "stale", NativeName = "/stale" } }
            }
        };
        // Manually-pumped post queue so we can interleave a disconnect between
        // the commands.list snapshot's marshaled delivery being enqueued and run.
        var queued = new List<Action>();
        var provider = new OpenClawChatDataProvider(bridge, post: a => queued.Add(a));
        var delivered = new List<ChatDataSnapshot>();
        provider.Changed += (_, e) => delivered.Add(e.Snapshot);

        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.EnsureCommandCatalogAsync(); // enqueues the command-catalog delivery

        // Disconnect runs and is itself enqueued; drain the queue in order. The
        // command-catalog delivery re-checks the epoch and, finding it bumped by
        // the disconnect, drops itself — so the last delivered snapshot reflects
        // the disconnect (no stale commands), not "connected + /stale".
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        foreach (var action in queued.ToArray())
            action();

        Assert.NotEmpty(delivered);
        // The command-catalog delivery re-checks the epoch (bumped by the
        // disconnect) and drops itself, so no delivered snapshot ever surfaces
        // the now-stale command — regardless of marshaled delivery ordering.
        Assert.DoesNotContain(delivered, s =>
            s.AvailableCommands is { Count: > 0 } cmds && cmds.Any(c => c.Name == "stale"));
        var last = delivered[^1];
        Assert.True(last.AvailableCommands is null || last.AvailableCommands.Count == 0,
            "A stale connected+commands snapshot must not be delivered after disconnect.");

        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LoadAsync_SeedsModelsFromBridgeSnapshot()
    {
        var bridge = new FakeBridge
        {
            Sessions = new[] { MainSession() },
            CurrentModels = new ModelsListInfo
            {
                Models = new List<ModelInfo> { new() { Id = "x", Name = "X" } }
            }
        };
        var provider = new OpenClawChatDataProvider(bridge);

        var snap = await provider.LoadAsync();

        Assert.Equal(new[] { "x" }, snap.AvailableModels);
    }

    [Fact]
    public async Task ModelsListUpdated_PopulatesProviderRichChoices()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseModels(new ModelsListInfo
        {
            Models = new List<ModelInfo>
            {
                new() { Id = "claude-opus-4.8", Name = "Claude Opus 4.8", Provider = "Anthropic", ContextWindow = 200000, IsDefault = true },
                new() { Id = "gemini-3.1-pro", Name = "Gemini 3.1 Pro", Provider = "Google", ContextWindow = 1000000, RequiresAuth = true },
                new() { Id = "local-llama", Provider = "Ollama", IsAvailable = false },
            }
        });

        var choices = snapshots[^1].ModelChoices;
        Assert.NotNull(choices);
        Assert.Equal(3, choices!.Count);

        Assert.Equal("claude-opus-4.8", choices[0].Id);
        Assert.Equal("Anthropic/claude-opus-4.8", choices[0].SelectionId);
        Assert.Equal("Claude Opus 4.8", choices[0].DisplayName);
        Assert.Equal("Anthropic", choices[0].Provider);
        Assert.Equal(200000, choices[0].ContextWindow);
        Assert.True(choices[0].IsDefault);

        Assert.True(choices[1].RequiresAuth);
        Assert.False(choices[2].IsAvailable);
        Assert.False(choices[2].IsSelectable);

        // AvailableModels stays a selectable id list for safe reconnect persistence.
        Assert.Equal(new[] { "claude-opus-4.8", "gemini-3.1-pro" }, snapshots[^1].AvailableModels);
    }

    [Fact]
    public async Task ModelsListUpdated_DedupesChoicesById()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseModels(new ModelsListInfo
        {
            Models = new List<ModelInfo>
            {
                new() { Id = "gpt-5.4", Name = "GPT-5.4" },
                new() { Id = "gpt-5.4", Name = "GPT-5.4 (dupe)" },
                new() { Id = "", Name = "no id" },
            }
        });

        var choices = snapshots[^1].ModelChoices!;
        Assert.Single(choices);
        Assert.Equal("gpt-5.4", choices[0].Id);
        Assert.Equal("GPT-5.4", choices[0].DisplayName); // first wins
    }

    [Fact]
    public async Task ModelsListUpdated_KeepsDuplicateRawModelIdsFromDifferentProviders()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseModels(new ModelsListInfo
        {
            Models = new List<ModelInfo>
            {
                new() { Id = "gpt-5.4", Name = "GPT-5.4", Provider = "openai" },
                new() { Id = "gpt-5.4", Name = "GPT-5.4 via OpenRouter", Provider = "openrouter" },
            }
        });

        var choices = snapshots[^1].ModelChoices!;
        Assert.Equal(2, choices.Count);
        Assert.Equal("openai/gpt-5.4", choices[0].SelectionId);
        Assert.Equal("openrouter/gpt-5.4", choices[1].SelectionId);
        Assert.Equal(new[] { "gpt-5.4" }, snapshots[^1].AvailableModels);
    }

    [Fact]
    public async Task SetModelAsync_ForwardsModelToBridge()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        await provider.SetModelAsync("main", "claude-opus-4.8");

        Assert.Equal(new[] { "main" }, bridge.PatchedModelKeys);
        Assert.Equal(new[] { "claude-opus-4.8" }, bridge.PatchedModels);
    }

    [Fact]
    public async Task SetModelAsync_EmptyModel_IsNoOp_NotSent()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        // The gateway's sessions.patch schema rejects an empty model (NonEmpty
        // string); a blank Set is a no-op. Clearing goes through ClearModelAsync.
        await provider.SetModelAsync("main", "");
        await provider.SetModelAsync("main", "   ");

        Assert.Empty(bridge.PatchedModels);
        Assert.Empty(bridge.ClearedModelKeys);
    }

    [Fact]
    public async Task ClearModelAsync_ClearsOverrideViaBridge()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        // The picker's "Default" entry clears the session's model override
        // (tri-state sessions.patch null) — distinct from a Set.
        await provider.ClearModelAsync("main");

        Assert.Equal(new[] { "main" }, bridge.ClearedModelKeys);
        Assert.Empty(bridge.PatchedModels);
    }

    [Fact]
    public async Task ThinkingProfiles_ProjectClearAndInvalidateCapabilitiesAcrossConnections()
    {
        var session = MainSession();
        session.Model = "m";
        session.Provider = "p";
        session.ThinkingLevel = "off";
        var context = new ThinkingContext(new("p", "m", "r"), new([new("off", "Off")], "off"));
        session.ThinkingContext = context;
        session.ThinkingDefaults = context;
        var (bridge, provider, snapshots, _) = CreateProvider([session]);
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseModels(new ModelsListInfo
            {
                Models = [new ModelInfo { Id = "m", Provider = "p", ThinkingContext = context }],
            });
            var before = snapshots[^1];
            var thread = Assert.Single(before.Threads);
            Assert.Equal("off", thread.ThinkingLevel);
            Assert.Same(context, thread.ThinkingContext);
            var cleared = session.Clone();
            cleared.ThinkingLevel = null;
            bridge.RaiseSessions([cleared]);
            Assert.Null(Assert.Single(snapshots[^1].Threads).ThinkingLevel);
            Assert.Equal("off", thread.ThinkingLevel);
            Assert.Same(context.Profile, ChatThinkingProfile.Resolve(
                Assert.Single(snapshots[^1].Threads), snapshots[^1].ModelChoices));
            await provider.SetModelAsync("main", "p/new");
            Assert.Empty(bridge.PatchedThinkingLevels);
            Assert.Empty(bridge.ClearedThinkingLevelKeys);
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.RaiseStatus(ConnectionStatus.Connected);
            var reconnected = snapshots[^1];
            Assert.Null(Assert.Single(reconnected.Threads).ThinkingContext);
            Assert.Null(Assert.Single(reconnected.Threads).ThinkingDefaults);
            Assert.Null(Assert.Single(reconnected.ModelChoices!).ThinkingContext);
            Assert.Null(ChatThinkingProfile.Resolve(Assert.Single(reconnected.Threads), reconnected.ModelChoices));
            Assert.Same(context, thread.ThinkingContext);
        }
    }

    [Fact]
    public async Task SetThinkingLevelAsync_ForwardsConcreteLevelToBridge()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        await provider.SetThinkingLevelAsync("main", "high");

        Assert.Equal([("main", "high")], bridge.PatchedThinkingLevels);
        Assert.Empty(bridge.ClearedThinkingLevelKeys);
    }

    [Fact]
    public async Task ClearThinkingLevelAsync_ClearsOverrideViaBridge()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        await provider.ClearThinkingLevelAsync("main");

        Assert.Equal(["main"], bridge.ClearedThinkingLevelKeys);
        Assert.Empty(bridge.PatchedThinkingLevels);
    }

    [Fact]
    public async Task SendMessageAsync_WaitsForInFlightThinkingLevelClearBeforeGatewaySend()
    {
        var patchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.ClearSessionThinkingLevelBehavior = _ =>
        {
            patchStarted.TrySetResult();
            return releasePatch.Task;
        };
        await provider.LoadAsync();

        var clearTask = provider.ClearThinkingLevelAsync("main");
        await patchStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var sendTask = provider.SendMessageAsync("main", "Use default reasoning");
        await Task.Delay(50);

        Assert.Empty(bridge.SentMessages);
        releasePatch.SetResult();
        await Task.WhenAll(clearTask, sendTask);

        Assert.Equal(["main"], bridge.ClearedThinkingLevelKeys);
        Assert.Equal(["Use default reasoning"], bridge.SentMessages);
    }

    [Fact]
    public async Task SendMessageAsync_WaitsForInFlightModelPatchBeforeGatewaySend()
    {
        var patchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.PatchSessionModelBehavior = (_, _) =>
        {
            patchStarted.TrySetResult();
            return releasePatch.Task;
        };
        await provider.LoadAsync();
        snapshots.Clear();

        var modelTask = provider.SetModelAsync("main", "openai/gpt-5.4");
        var sendTask = provider.SendMessageAsync("main", "Hello");
        await Task.Delay(50);

        Assert.Single(snapshots);
        Assert.Empty(bridge.SentMessages);

        await patchStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        releasePatch.SetResult();
        await Task.WhenAll(modelTask, sendTask);

        Assert.Equal(new[] { "openai/gpt-5.4" }, bridge.PatchedModels);
        Assert.Equal(new[] { "Hello" }, bridge.SentMessages);
    }

    [Fact]
    public async Task SendMessageAsync_ModelPatchWait_DropsDispatchAfterReconnect()
    {
        var patchStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePatch = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.PatchSessionModelBehavior = (_, _) =>
        {
            patchStarted.TrySetResult();
            return releasePatch.Task;
        };
        await provider.LoadAsync();

        var modelTask = provider.SetModelAsync("main", "openai/gpt-5.4");
        await patchStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var sendTask = provider.SendMessageAsync("main", "stale after reconnect");
        await Task.Delay(50);
        Assert.Empty(bridge.SentMessages);

        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.SendMessageAsync("main", "fresh after reconnect");
        Assert.Empty(bridge.SentMessages);
        releasePatch.SetResult();
        await Task.WhenAll(modelTask, sendTask);

        await WaitForConditionAsync(() => bridge.SentMessages.Count == 1);
        Assert.Equal(new[] { "fresh after reconnect" }, bridge.SentMessages);
        var staleMessage = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
        Assert.Equal("stale after reconnect", staleMessage.Text);
        Assert.Equal(ChatQueuedMessageSendState.Failed, staleMessage.SendState);
        Assert.Equal(ChatQueueState.ConnectionDroppedBeforeAcceptError, staleMessage.ErrorText);
    }

    [Fact]
    public async Task SendMessageAsync_InFlightResultAfterReconnect_EndsStaleTurn()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = async (_, _, _) =>
        {
            sendStarted.TrySetResult();
            await releaseSend.Task;
        };
        await provider.LoadAsync();

        var staleSend = provider.SendMessageAsync("main", "in flight");
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.SendBehavior = null;
        await provider.SendMessageAsync("main", "fresh after stale result");
        releaseSend.SetResult();
        await staleSend;

        await WaitForConditionAsync(() => bridge.SentMessages.Count == 2);
        Assert.Equal(
            new[] { "in flight", "fresh after stale result" },
            bridge.SentMessages);
    }

    [Fact]
    public async Task SendMessageAsync_StaleFailureAfterReconnect_DrainsFreshMessage()
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendResults.Enqueue(new ChatSendResult
        {
            RunId = "fresh-run",
            Status = "started"
        });
        bridge.SendBehavior = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref sendCount) != 1)
                return;
            sendStarted.TrySetResult();
            await releaseSend.Task;
            throw new GatewayRequestNotSentException(
                "Gateway connection changed before chat.send could be sent.");
        };
        await provider.LoadAsync();

        var staleSend = provider.SendMessageAsync("main", "failing in flight");
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        bridge.RaiseStatus(ConnectionStatus.Connected);
        await provider.SendMessageAsync("main", "fresh after stale failure");
        releaseSend.SetResult();
        await staleSend;

        await WaitForConditionAsync(() => bridge.SentMessages.Count == 2);
        Assert.Equal(
            new[] { "failing in flight", "fresh after stale failure" },
            bridge.SentMessages);
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposerPort_StaleFailureAfterReconnect_IsNotAccepted(bool withAttachment)
    {
        var sendStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        await using var providerLifetime = provider;
        bridge.SendBehavior = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref sendCount) != 1)
                return;
            sendStarted.TrySetResult();
            await releaseSend.Task;
            throw new InvalidOperationException("stale failure");
        };
        var initialSnapshot = await provider.LoadAsync();
        var dispatcher = new Presentation.RecordingUiDispatcher();
        using var settingsDirectory = new OpenClaw.TestSupport.TempDirectory();
        using var settingsStore = new SettingsStore(new SettingsManager(settingsDirectory.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, settingsStore, new SandboxStatusStore());
        using var staleComposer = factory.Create(
            provider, new ChatComposerHostActions(null, null, null, null, null), initialSpeakerMuted: false);
        using var freshComposer = factory.Create(
            provider, new ChatComposerHostActions(null, null, null, null, null), initialSpeakerMuted: false);
        var inputs = new ChatComposerInputs(
            "connected", false, initialSnapshot.Threads.Single(thread => thread.Id == "main"),
            [], [], false, [], null, false);
        staleComposer.ApplyInputs(inputs);
        staleComposer.ViewModel.SetDraft("failing in flight");
        var attachment = new ChatAttachment { FileName = "keep.txt", MimeType = "text/plain", Content = "a2VlcA==" };
        if (withAttachment)
            staleComposer.ViewModel.AddAttachments([attachment]);

        var staleSend = staleComposer.Controller.SendAsync();
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        bridge.RaiseStatus(ConnectionStatus.Connected);
        freshComposer.ApplyInputs(inputs);
        freshComposer.ViewModel.SetDraft("fresh after stale failure");
        freshComposer.ViewModel.AddAttachments([new ChatAttachment { FileName = "queued.txt" }]);
        try
        {
            Assert.True(await freshComposer.Controller.SendAsync());
            Assert.Empty(freshComposer.ViewModel.Draft);
            Assert.Empty(freshComposer.ViewModel.PendingAttachments);
            Assert.Single(bridge.SentMessages);
            var queued = Assert.Single(GetQueuedMessages(snapshots[^1], "main"));
            Assert.StartsWith("fresh after stale failure\n", queued.Text);
            Assert.Contains("queued.txt", queued.Text);
        }
        finally
        {
            releaseSend.TrySetResult();
        }
        var staleAccepted = await staleSend;

        Assert.False(staleAccepted);
        Assert.Equal("failing in flight", staleComposer.ViewModel.Draft);
        Assert.False(staleComposer.ViewModel.IsSending);
        if (withAttachment)
            Assert.Same(attachment, Assert.Single(staleComposer.ViewModel.PendingAttachments));
        else
            Assert.Empty(staleComposer.ViewModel.PendingAttachments);
        Assert.DoesNotContain(notifications, note => note.Message == "stale failure");
        await WaitForConditionAsync(() => bridge.SentMessages.Count == 2);
        Assert.Equal(["failing in flight", "fresh after stale failure"], bridge.SentMessages);
    }

    [Fact]
    public async Task SendMessageAsync_ContinuesWhenInFlightModelPatchFails()
    {
        var patchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.PatchSessionModelBehavior = async (_, _) =>
        {
            patchStarted.SetResult();
            await releasePatch.Task;
            throw new InvalidOperationException("patch failed");
        };
        await provider.LoadAsync();
        snapshots.Clear();

        var modelTask = provider.SetModelAsync("main", "openai/gpt-5.4");
        await patchStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var sendTask = provider.SendMessageAsync("main", "Hello");
        await Task.Delay(50);

        Assert.Empty(bridge.SentMessages);
        releasePatch.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => modelTask);
        await sendTask;

        Assert.Equal(new[] { "openai/gpt-5.4" }, bridge.PatchedModels);
        Assert.Equal(new[] { "Hello" }, bridge.SentMessages);
        Assert.DoesNotContain(
            snapshots.SelectMany(s => s.Timelines["main"].Entries),
            e => e.Kind == ChatTimelineItemKind.Status && e.Text.Contains("patch failed"));
    }

    [Fact]
    public async Task ModelPatches_AreSerializedSoLatestSelectionCannotBeOvertaken()
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.PatchSessionModelBehavior = (_, model) =>
        {
            if (model == "openai/gpt-5.4")
                return releaseFirst.Task;
            if (model == "openai/gpt-5.4-pro")
                secondStarted.SetResult();
            return Task.CompletedTask;
        };
        await provider.LoadAsync();

        var firstTask = provider.SetModelAsync("main", "openai/gpt-5.4");
        var secondTask = provider.SetModelAsync("main", "openai/gpt-5.4-pro");
        await Task.Delay(50);

        Assert.False(secondStarted.Task.IsCompleted);

        releaseFirst.SetResult();
        await Task.WhenAll(firstTask, secondTask);

        Assert.True(secondStarted.Task.IsCompleted);
        Assert.Equal(new[] { "openai/gpt-5.4", "openai/gpt-5.4-pro" }, bridge.PatchedModels);
    }


    [Fact]
    public async Task LoadHistoryAsync_CapturesPerEntryTimestamps()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user",      Text = "Q",  State = "final", Ts = 1714600000000 },
                new ChatMessageInfo { Role = "assistant", Text = "A",  State = "final", Ts = 1714600001000 },
            }
        });
        await provider.LoadAsync();

        await provider.LoadHistoryAsync("main");

        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(2, meta.Count);
        var entries = (await provider.LoadAsync()).Timelines["main"].Entries;
        var userTs = meta[entries[0].Id].Timestamp;
        var asstTs = meta[entries[1].Id].Timestamp;
        Assert.NotNull(userTs);
        Assert.NotNull(asstTs);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1714600000000).ToLocalTime(), userTs);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1714600001000).ToLocalTime(), asstTs);
    }

    [Fact]
    public async Task LoadHistoryAsync_AssignsModelFromActiveSession()
    {
        var session = new SessionInfo { Key = "main", IsMain = true, DisplayName = "Main", Model = "gpt-5.5" };
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[] { new ChatMessageInfo { Role = "user", Text = "Hi", State = "final", Ts = 1 } }
        });
        await provider.LoadAsync();

        await provider.LoadHistoryAsync("main");

        var meta = provider.GetEntryMetadata("main");
        var entry = (await provider.LoadAsync()).Timelines["main"].Entries[0];
        Assert.Equal("gpt-5.5", meta[entry.Id].Model);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadHistoryAsync_CapturesAssistantUsageMetadata(bool usageFreeLiveFinal)
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    Role = "assistant",
                    OpenClawId = "assistant-history",
                    Text = "A",
                    State = "final",
                    Ts = 1714600001000,
                    InputTokens = 10,
                    OutputTokens = 20,
                    ResponseTokens = 30,
                    ContextPercent = 4,
                },
            }
        });
        await provider.LoadAsync();
        if (usageFreeLiveFinal)
        {
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "assistant", Text = "A", State = "final",
                OpenClawId = "assistant-history", Ts = 1714600001004,
            });
        }
        await provider.LoadHistoryAsync("main");

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(10, meta[entry.Id].InputTokens);
        Assert.Equal(20, meta[entry.Id].OutputTokens);
        Assert.Equal(30, meta[entry.Id].ResponseTokens);
        Assert.Equal(4, meta[entry.Id].ContextPercent);
        var session = MainSession();
        session.TotalTokens = 100;
        bridge.RaiseSessions([session], timestamp: usageFreeLiveFinal ? 1714600001003 : 1714600000999);
        Assert.Equal(30, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
        session.TotalTokens = 20;
        bridge.RaiseSessions([session], timestamp: 1714600001005);
        Assert.Equal(20, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("sequence")]
    [InlineData("content")]
    [InlineData("sequence-multipart")]
    [InlineData("sequence-multipart-prior")]
    public async Task LoadHistoryAsync_MatchedAssistantRetainsNewerUsageFence(string match)
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        const long timestamp = 1714600005000;
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "final", State = "final",
            Ts = timestamp, ResponseTokens = 1_500,
            OpenClawId = match == "id" ? "assistant-1" : null,
            OpenClawSeq = match.StartsWith("sequence", StringComparison.Ordinal) ? 1 : null,
        });
        var session = MainSession();
        session.ContextTokens = 5_000;
        session.TotalTokens = 800;
        bridge.RaiseSessions([session], timestamp: timestamp + 4);
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = [new ChatMessageInfo
            {
                Role = "assistant", Text = "final", State = "final",
                Ts = timestamp, ResponseTokens = 1_500,
                OpenClawId = match == "id" ? "assistant-1" : null,
                OpenClawSeq = match.StartsWith("sequence", StringComparison.Ordinal) ? 1 : null,
                ContentParts = match.StartsWith("sequence-multipart", StringComparison.Ordinal) ?
                [
                    new() { Kind = ChatMessageContentPartKind.Text, Text = "before tool" },
                    new() { Kind = ChatMessageContentPartKind.Tool, Tool = new()
                    {
                        Kind = ChatToolContentKind.Call, CallId = "call-history", ToolName = "exec",
                    } },
                    new() { Kind = ChatMessageContentPartKind.Text, Text = "final" },
                ] : [],
            }],
        });
        if (match == "sequence-multipart-prior")
        {
            await provider.LoadHistoryAsync("main", force: true);
            bridge.RaiseSessions([session], timestamp: timestamp + 4);
        }
        await provider.LoadHistoryAsync("main", force: true);
        var entry = (await provider.LoadAsync()).Timelines["main"].Entries.Last(
            entry => entry.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal(800, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
        session.TotalTokens = 1_200;
        bridge.RaiseSessions([session], timestamp: timestamp + 3);
        Assert.Equal(800, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
        session.TotalTokens = 600;
        bridge.RaiseSessions([session], timestamp: timestamp + 5);
        Assert.Equal(600, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
    }

    [Theory]
    [InlineData(1_500, 1_000, 500, true, false)]
    [InlineData(1_500, null, null, true, false)]
    [InlineData(1_500, null, null, true, true)]
    [InlineData(1_250, 1_000, 250, false, false)]
    [InlineData(1_500, 1_100, 400, false, false)]
    public async Task LoadHistoryAsync_UndatedReplayPreservesOnlyEquivalentUsageMeasurement(
        int replayTotal, int? replayInput, int? replayOutput, bool equivalent, bool missingCapacity)
    {
        var session = MainSession();
        session.ContextTokens = 5_000;
        var (bridge, provider, _, _) = CreateProvider([session]);
        await using var _ = provider;
        await provider.LoadAsync();
        const long timestamp = 1714600005000;
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "final", State = "final",
            Ts = timestamp, InputTokens = 1_000, OutputTokens = 500, ResponseTokens = 1_500,
        });
        if (missingCapacity)
            bridge.RaiseSessions([MainSession()], timestamp: timestamp + 10);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "final", State = "final",
            InputTokens = replayInput, OutputTokens = replayOutput, ResponseTokens = replayTotal,
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var replayMetadata = provider.GetEntryMetadata("main")[entry.Id];
        Assert.Equal(replayTotal, replayMetadata.ResponseTokens);
        Assert.Equal(5_000, replayMetadata.ContextTokens);
        Assert.Equal(timestamp, replayMetadata.UsageSnapshotTimestamp);
        Assert.Equal(equivalent ? timestamp : (long?)null, replayMetadata.UsageMeasurementTimestamp);

        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = [new ChatMessageInfo
            {
                Role = "assistant", Text = "final", State = "final",
                Ts = timestamp - 1, ResponseTokens = 1_000, ContextPercent = 20,
            }],
        });
        await provider.LoadHistoryAsync("main", force: true);
        entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var historyMetadata = provider.GetEntryMetadata("main")[entry.Id];
        Assert.Equal(equivalent ? 1_500 : 1_000, historyMetadata.ResponseTokens);
        Assert.Equal(equivalent ? timestamp : timestamp - 1, historyMetadata.UsageMeasurementTimestamp);
        Assert.Equal(timestamp, historyMetadata.UsageSnapshotTimestamp);
        Assert.Equal(equivalent ? "1.5K/5.0K (30%)" : "1.0K/5.0K (20%)",
            ChatUsageFormatter.Format(historyMetadata));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LoadHistoryAsync_UsesCorrectedHistoryUsageWithoutNewerMeasurement(bool cachedLiveUsage, bool hasContribution)
    {
        var session = MainSession();
        session.TotalTokens = cachedLiveUsage ? 1_500 : 0;
        var (bridge, provider, _, _) = CreateProvider([session]);
        await provider.LoadAsync();
        const long timestamp = 1714600005000;
        var history = new ChatMessageInfo
        {
            Role = "assistant", Text = "final", State = "final",
            OpenClawId = "assistant-correction", Ts = timestamp, ResponseTokens = 1_500,
        };
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main", Messages = [history],
        });
        if (cachedLiveUsage)
        {
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "assistant", Text = "final", State = "delta",
                OpenClawId = history.OpenClawId, Ts = timestamp,
                ResponseTokens = hasContribution ? 1_500 : null,
            });
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main", Role = "assistant", Text = "final", State = "final",
                OpenClawId = history.OpenClawId, Ts = timestamp + 5,
            });
        }
        else
        {
            await provider.LoadHistoryAsync("main");
        }
        history.ResponseTokens = cachedLiveUsage && !hasContribution ? 2_000 : 800;
        await provider.LoadHistoryAsync("main", force: true);
        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        Assert.Equal(history.ResponseTokens, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
        session.TotalTokens = 100;
        bridge.RaiseSessions([session], timestamp: cachedLiveUsage ? timestamp + 4 : timestamp - 1);
        Assert.Equal(history.ResponseTokens, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
    }

    [Fact]
    public async Task LoadHistoryAsync_DoesNotTransferAssistantUsageToControlNote()
    {
        var (bridge, provider, _, _) = CreateProvider([MainSession()]);
        await provider.LoadAsync();
        const string text = "System: Exec completed (exit 0)";
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = text, State = "final",
            OpenClawId = "control-note", Ts = 1714600005001, ResponseTokens = 1_500,
        });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main", Messages = [new ChatMessageInfo
            {
                Role = "assistant", Text = text, State = "final",
                OpenClawId = "control-note", Ts = 1714600005000,
            }],
        });
        await provider.LoadHistoryAsync("main", force: true);
        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.Status, entry.Kind);
        Assert.Null(provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
    }

    [Fact]
    public async Task SendMessageAsync_AssignsTimestampToLocalUserEntry()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        var before = DateTimeOffset.Now.AddSeconds(-1);
        await provider.SendMessageAsync("main", "hi");
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "hi",
            State = "final"
        });
        var after = DateTimeOffset.Now.AddSeconds(1);

        var snap = await provider.LoadAsync();
        var entry = snap.Timelines["main"].Entries[0];
        var meta = provider.GetEntryMetadata("main");
        Assert.True(meta.TryGetValue(entry.Id, out var m) && m.Timestamp.HasValue);
        Assert.InRange(m!.Timestamp!.Value, before, after);
    }

    [Fact]
    public async Task ChatMessageReceived_AssistantFinal_AssignsMetadata()
    {
        var session = new SessionInfo { Key = "main", IsMain = true, DisplayName = "Main", Model = "claude-sonnet-4.6" };
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ok",
            State = "final",
            Ts = 1714600005000
        });

        var snap = await provider.LoadAsync();
        var entry = snap.Timelines["main"].Entries[0];
        var meta = provider.GetEntryMetadata("main");
        Assert.True(meta.TryGetValue(entry.Id, out var m));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1714600005000).ToLocalTime(), m!.Timestamp);
        Assert.Equal("claude-sonnet-4.6", m.Model);
    }

    [Fact]
    public async Task ChatMessageReceived_AssistantFinal_MergesUsageMetadataOntoStreamingEntry()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "partial",
            State = "delta",
            Ts = 1714600005000
        });

        var firstSnap = await provider.LoadAsync();
        var entryId = Assert.Single(firstSnap.Timelines["main"].Entries).Id;

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = 1714600006000,
            InputTokens = 12,
            OutputTokens = 34,
            ResponseTokens = 46,
            ContextPercent = 7
        });

        var snap = await provider.LoadAsync();
        var entry = Assert.Single(snap.Timelines["main"].Entries);
        Assert.Equal(entryId, entry.Id);
        Assert.Equal("final", entry.Text);

        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(12, meta[entry.Id].InputTokens);
        Assert.Equal(34, meta[entry.Id].OutputTokens);
        Assert.Equal(46, meta[entry.Id].ResponseTokens);
        Assert.Equal(7, meta[entry.Id].ContextPercent);
    }

    [Fact]
    public async Task ChatMessageReceived_AssistantFinal_UsesLatestRequestUsageAcrossAssistantMessages()
    {
        var session = new SessionInfo
        {
            Key = "main",
            IsMain = true,
            DisplayName = "Main session",
            Status = "active",
            ContextTokens = 144_000,
        };
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "first",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 20,
            OutputTokens = 7,
            ResponseTokens = 27,
        });

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "again",
            State = "final",
            Ts = 1714600005500,
        });

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "second",
            State = "final",
            Ts = 1714600006000,
            InputTokens = 20,
            OutputTokens = 5,
            ResponseTokens = 25,
        });

        var entries = (await provider.LoadAsync()).Timelines["main"].Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToArray();
        Assert.Equal(2, entries.Length);

        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(27, meta[entries[0].Id].ResponseTokens);
        Assert.Equal(25, meta[entries[1].Id].ResponseTokens);
        Assert.Equal(144_000, meta[entries[1].Id].ContextTokens);
    }

    [Fact]
    public async Task ChatMessageReceived_DuplicateAssistantFinal_DoesNotDoubleAccumulateUsage()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        var message = new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "same",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 20,
            OutputTokens = 7,
            ResponseTokens = 27,
        };

        bridge.RaiseChat(message);
        bridge.RaiseChat(message);

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(27, meta[entry.Id].ResponseTokens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChatMessageReceived_DuplicateAssistantFinal_DoesNotUndoAuthoritativeSessionUsage(bool hasTimestamp)
    {
        var session = MainSession();
        session.TotalTokens = 1_000;
        session.ContextTokens = 5_000;
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        await provider.LoadAsync();

        var message = new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "same",
            State = "final",
            Ts = hasTimestamp ? 1714600005000 : 0,
            InputTokens = 1_000,
            OutputTokens = 500,
            ResponseTokens = 1_500,
        };
        bridge.RaiseChat(message);

        bridge.RaiseSessions(
        [
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Main session",
                TotalTokens = 2_000,
                ContextTokens = 5_000,
            }
        ], hasTimestamp: hasTimestamp);
        bridge.RaiseChat(message);

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(2_000, meta[entry.Id].ResponseTokens);
        Assert.Equal(1_500, meta[entry.Id].UsageContributionTokens);
    }

    [Fact]
    public async Task SessionUsageSnapshot_ReconcilesNewerAssistantContribution()
    {
        var session = MainSession();
        session.InputTokens = 1_500;
        session.OutputTokens = 500;
        session.TotalTokens = 2_000;
        session.ContextTokens = 5_000;
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "newer",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 1_000,
            OutputTokens = 500,
            ResponseTokens = 1_500,
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(1_500, meta[entry.Id].ResponseTokens);
        Assert.Equal(5_000, meta[entry.Id].ContextTokens);

        bridge.RaiseSessions(new[]
        {
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Main session",
                InputTokens = 1_500,
                OutputTokens = 500,
                TotalTokens = 2_000,
                ContextTokens = 5_000,
            }
        });

        meta = provider.GetEntryMetadata("main");
        Assert.Equal(2_000, meta[entry.Id].ResponseTokens);
    }

    [Theory]
    [InlineData(true, 12, 480)]
    [InlineData(true, 60_000, 480)]
    [InlineData(false, 12, 480)]
    [InlineData(false, 60_000, 480)]
    public async Task SessionUsageSnapshot_MissingTotalDoesNotPromoteBillingCounters(
        bool hasMeasurement, long inputTokens, long outputTokens)
    {
        var session = MainSession();
        session.ContextTokens = 200_000;
        var (bridge, provider, _, _) = CreateProvider([session]);
        await using var _ = provider;
        await provider.LoadAsync();
        const long timestamp = 1714600005000;
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "final", State = "final",
            Ts = timestamp, ResponseTokens = hasMeasurement ? 50_000 : null,
        });
        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var before = provider.GetEntryMetadata("main")[entry.Id];
        session.InputTokens = inputTokens;
        session.OutputTokens = outputTokens;
        bridge.RaiseSessions([session], timestamp: timestamp + 10);

        var after = provider.GetEntryMetadata("main")[entry.Id];
        Assert.Equal(before, after);
        Assert.False(after.UsageSnapshotIsAuthoritative);
        Assert.Equal(hasMeasurement ? "50.0K/200.0K (25%)" : null, ChatUsageFormatter.Format(after));

        session.TotalTokens = 40_000;
        bridge.RaiseSessions([session], timestamp: timestamp + 5);
        after = provider.GetEntryMetadata("main")[entry.Id];
        Assert.Equal(40_000, after.ResponseTokens);
        Assert.Equal(timestamp + 5, after.UsageMeasurementTimestamp);
        Assert.True(after.UsageSnapshotIsAuthoritative);
        Assert.Equal("40.0K/200.0K (20%)", ChatUsageFormatter.Format(after));
    }

    [Fact]
    public async Task ChatMessageReceived_UsageFreeFinalRetainsCachedBillingFallback()
    {
        var session = MainSession();
        session.InputTokens = 100;
        session.OutputTokens = 20;
        session.ContextTokens = 1_000;
        var (bridge, provider, _, _) = CreateProvider([session]);
        await using var _ = provider;
        await provider.LoadAsync();
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "final", State = "final",
            Ts = 1714600005000,
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var metadata = provider.GetEntryMetadata("main")[entry.Id];
        Assert.Equal(120, metadata.ResponseTokens);
        Assert.False(metadata.UsageSnapshotIsAuthoritative);
        Assert.Null(metadata.UsageMeasurementTimestamp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionUsageSnapshot_DelayedRepliesCannotRewindAssistantOrNewerCorrection(bool hasContribution)
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        const long finalTimestamp = 1714600005000;
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = finalTimestamp,
            ResponseTokens = hasContribution ? 1_500 : null,
        });
        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var session = MainSession();
        session.ContextTokens = 5_000;
        session.TotalTokens = 1_000;

        if (hasContribution)
        {
            // A timestamp-free replay must retain the last known server freshness bound.
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "final",
                State = "final",
                ResponseTokens = 1_500,
            });
        }

        // This list was prepared before the assistant final, but arrived after it.
        bridge.RaiseSessions([session], timestamp: finalTimestamp - 1);
        Assert.Equal(hasContribution ? 1_500 : (int?)null, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);

        // A genuinely newer correction may decrease usage after compaction.
        session.TotalTokens = 800;
        bridge.RaiseSessions([session], timestamp: finalTimestamp + 2);
        Assert.Equal(800, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);

        // Equal-usage snapshots still advance the freshness fence.
        bridge.RaiseSessions([session], timestamp: finalTimestamp + 4);
        session.TotalTokens = 1_200;
        bridge.RaiseSessions([session], timestamp: finalTimestamp + 3);
        Assert.Equal(800, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);

        // Replayed finals also seed cached session usage when no contribution was reported.
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = finalTimestamp,
            ResponseTokens = hasContribution ? 1_500 : null,
        });
        Assert.Equal(800, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionUsageSnapshot_StreamedUsageFreeFinalAdvancesFreshness(bool deltaHasUsage)
    {
        var session = MainSession();
        session.TotalTokens = 1_500;
        session.ContextTokens = 5_000;
        var (bridge, provider, _, _) = CreateProvider([session]);
        await provider.LoadAsync();
        const long deltaTimestamp = 1714600005000;
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "streamed",
            State = "delta", Ts = deltaTimestamp,
            ResponseTokens = deltaHasUsage ? 1_500 : null,
        });
        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "streamed final",
            State = "final", Ts = deltaTimestamp + 5,
        });
        Assert.Equal(entry.Id, Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries).Id);
        Assert.Equal(1_500, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);

        session.TotalTokens = 1_000;
        bridge.RaiseSessions([session], timestamp: deltaTimestamp + 3);
        Assert.Equal(1_500, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);

        session.TotalTokens = 800;
        bridge.RaiseSessions([session], timestamp: deltaTimestamp + 6);
        Assert.Equal(800, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main", Role = "assistant", Text = "streamed final",
            State = "final", Ts = deltaTimestamp + 5,
        });
        Assert.Equal(800, provider.GetEntryMetadata("main")[entry.Id].ResponseTokens);
    }

    [Fact]
    public async Task SessionsUpdated_ActivityOnlyCachedUsageDoesNotReplaceContributionOrCorrection()
    {
        var session = MainSession();
        session.TotalTokens = 1_000;
        session.ContextTokens = 5_000;
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "newer",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 1_000,
            OutputTokens = 500,
            ResponseTokens = 1_500,
        });

        var cached = new SessionInfo
        {
            Key = "main",
            IsMain = true,
            DisplayName = "Main session",
            TotalTokens = 1_000,
            ContextTokens = 5_000,
            CurrentActivity = "Running tool",
        };
        bridge.RaiseSessions([cached], hasAuthoritativeUsage: false);

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(1_500, meta[entry.Id].ResponseTokens);
        Assert.Equal(1_500, meta[entry.Id].UsageContributionTokens);

        var authoritative = new SessionInfo
        {
            Key = "main",
            IsMain = true,
            DisplayName = "Main session",
            TotalTokens = 2_000,
            ContextTokens = 5_000,
        };
        bridge.RaiseSessions([authoritative]);
        authoritative.CurrentActivity = "Running another tool";
        bridge.RaiseSessions([authoritative], hasAuthoritativeUsage: false);

        meta = provider.GetEntryMetadata("main");
        Assert.Equal(2_000, meta[entry.Id].ResponseTokens);
        Assert.Equal(1_500, meta[entry.Id].UsageContributionTokens);
    }

    [Fact]
    public async Task SessionsUpdated_ClearsStalePercentWhenAuthoritativeUsageMatchesContribution()
    {
        var session = MainSession();
        session.InputTokens = 1_500;
        session.OutputTokens = 500;
        session.TotalTokens = 2_000;
        session.ContextTokens = 5_000;
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        await provider.LoadAsync();

        var message = new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 1_500,
            OutputTokens = 500,
            ResponseTokens = 2_000,
            ContextPercent = 100,
        };
        bridge.RaiseChat(message);

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var meta = provider.GetEntryMetadata("main");
        Assert.Equal("5.0K/5.0K (100%)", ChatUsageFormatter.Format(meta[entry.Id]));

        bridge.RaiseSessions(new[]
        {
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Main session",
                InputTokens = 1_500,
                OutputTokens = 500,
                TotalTokens = 2_000,
                ContextTokens = 5_000,
            }
        });

        meta = provider.GetEntryMetadata("main");
        Assert.Equal(2_000, meta[entry.Id].ResponseTokens);
        Assert.Null(meta[entry.Id].ContextPercent);
        Assert.Equal(2_000, meta[entry.Id].UsageContributionTokens);
        Assert.Equal("2.0K/5.0K (40%)", ChatUsageFormatter.Format(meta[entry.Id]));

        bridge.RaiseChat(message);
        meta = provider.GetEntryMetadata("main");
        Assert.Null(meta[entry.Id].ContextPercent);
        Assert.Equal("2.0K/5.0K (40%)", ChatUsageFormatter.Format(meta[entry.Id]));
    }

    [Fact]
    public async Task SessionsUpdated_SnapshotsThreadUsageOntoLatestAssistantWithoutOwnUsage()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = 1714600005000
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);

        bridge.RaiseSessions(new[]
        {
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Main session",
                InputTokens = 200,
                OutputTokens = 50,
                TotalTokens = 999,
                ContextTokens = 5_000,
            }
        });

        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(999, meta[entry.Id].ResponseTokens);
        Assert.Equal(5_000, meta[entry.Id].ContextTokens);
    }

    [Fact]
    public async Task SessionsUpdated_OverwritesLatestAssistantResponseUsageWithCumulativeUsage()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 1_000,
            OutputTokens = 500,
            ResponseTokens = 1_500,
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);

        bridge.RaiseSessions(new[]
        {
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Main session",
                InputTokens = 20_000,
                OutputTokens = 3_700,
                TotalTokens = 23_500,
                ContextTokens = 400_000,
            }
        });

        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(23_500, meta[entry.Id].ResponseTokens);
        Assert.Equal(400_000, meta[entry.Id].ContextTokens);
    }

    [Fact]
    public async Task SessionsUpdated_CanLowerExistingAssistantUsageSnapshot()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 5_000,
            OutputTokens = 1_900,
            ResponseTokens = 6_900,
            ContextPercent = 100,
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);

        bridge.RaiseSessions(new[]
        {
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Main session",
                InputTokens = 3_000,
                OutputTokens = 1_100,
                TotalTokens = 4_100,
                ContextTokens = 400_000,
            }
        });

        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(4_100, meta[entry.Id].ResponseTokens);
        Assert.Equal(400_000, meta[entry.Id].ContextTokens);
        Assert.Null(meta[entry.Id].ContextPercent);
        Assert.Equal("4.1K/400.0K (1%)", ChatUsageFormatter.Format(meta[entry.Id]));

        bridge.RaiseSessions(new[]
        {
            new SessionInfo
            {
                Key = "main",
                IsMain = true,
                DisplayName = "Main session",
                InputTokens = 3_000,
                OutputTokens = 1_100,
                TotalTokens = 4_100,
                ContextTokens = 400_000,
            }
        });

        meta = provider.GetEntryMetadata("main");
        Assert.Equal(4_100, meta[entry.Id].ResponseTokens);
        Assert.Equal(400_000, meta[entry.Id].ContextTokens);
    }

    [Fact]
    public async Task SessionsUpdated_SnapshotsMainSessionUsageOntoLegacyMainTimeline()
    {
        var (bridge, provider, _, _) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = 1714600005000,
            InputTokens = 20,
            OutputTokens = 6,
            ResponseTokens = 26,
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);

        bridge.RaiseSessions(new[]
        {
            new SessionInfo
            {
                Key = "agent:main:main",
                IsMain = true,
                DisplayName = "Main session",
                InputTokens = 1_000,
                OutputTokens = 100,
                TotalTokens = 1_100,
                ContextTokens = 144_000,
            }
        });

        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(1_100, meta[entry.Id].ResponseTokens);
        Assert.Equal(144_000, meta[entry.Id].ContextTokens);
    }

    [Fact]
    public async Task ChatMessageReceived_Final_SnapshotsExistingThreadUsageOntoAssistant()
    {
        var session = new SessionInfo
        {
            Key = "main",
            IsMain = true,
            DisplayName = "Main session",
            Status = "active",
            InputTokens = 200,
            OutputTokens = 50,
            TotalTokens = 999,
            ContextTokens = 5_000,
        };
        var (bridge, provider, _, _) = CreateProvider(new[] { session });
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "final",
            State = "final",
            Ts = 1714600005000
        });

        var entry = Assert.Single((await provider.LoadAsync()).Timelines["main"].Entries);
        var meta = provider.GetEntryMetadata("main");
        Assert.Equal(999, meta[entry.Id].ResponseTokens);
        Assert.Equal(5_000, meta[entry.Id].ContextTokens);
    }

    [Fact]
    public async Task GetEntryMetadata_MissingThread_ReturnsEmpty()
    {
        var (_, provider, _, _) = CreateProvider();
        await provider.LoadAsync();

        var meta = provider.GetEntryMetadata("nonexistent");

        Assert.NotNull(meta);
        Assert.Empty(meta);
    }

    [Fact]
    public async Task GetEntryMetadata_ReturnsDefensiveCopy()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        await provider.SendMessageAsync("main", "hi");

        var snapshot1 = (Dictionary<string, ChatEntryMetadata>)provider.GetEntryMetadata("main");
        var initialCount = snapshot1.Count;
        snapshot1.Clear();   // mutate the returned copy

        var snapshot2 = provider.GetEntryMetadata("main");
        Assert.Equal(initialCount, snapshot2.Count);
    }

    [Fact]
    public async Task LoadHistoryAsync_AfterLiveActivity_DoesNotDuplicateEntries()
    {
        // Regression for HIGH 2: prior to the dedup fix, a live assistant
        // message that was later included in chat.history would appear twice
        // in the rebuilt timeline (once from the rebuild, once from the
        // append-prior step), and ID collisions could occur because both
        // sequences reused e1, e2, …
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user",      Text = "Hi",     State = "final", Ts = nowMs },
                new ChatMessageInfo { Role = "assistant", Text = "Hello!", State = "final", Ts = nowMs + 1000 }
            }
        });
        await provider.LoadAsync();

        // Simulate live activity arriving before history finishes loading:
        // a live assistant frame for the same content (within 5s of the
        // history timestamp). After history loads, this should be deduped.
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Hello!",
            State = "final",
            Ts = nowMs + 1000
        });

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Equal(2, timeline.Entries.Count);
        Assert.Equal("Hi", timeline.Entries[0].Text);
        Assert.Equal("Hello!", timeline.Entries[1].Text);

        // IDs must be unique even after the append step.
        var ids = timeline.Entries.Select(e => e.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task LoadHistoryAsync_AfterLiveActivity_PreservesNonDuplicateLiveEntries()
    {
        // Live status entries (e.g. an "Aborted" warning) that the gateway
        // doesn't replay in history should be preserved after history load,
        // and re-IDed when their original IDs collide with the rebuilt set.
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user",      Text = "Hi",     State = "final", Ts = nowMs },
                new ChatMessageInfo { Role = "assistant", Text = "Hello!", State = "final", Ts = nowMs + 1000 }
            }
        });
        await provider.LoadAsync();

        // A live event the history will NOT carry — must survive the rebuild.
        bridge.RaiseAgent(MakeAgentEvent(
            "lifecycle",
            "{\"phase\":\"error\",\"message\":\"net glitch\"}",
            runId: "run"));

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status && e.Text.Contains("net glitch"));

        // All entry IDs unique post-rebuild.
        var ids = timeline.Entries.Select(e => e.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task LoadHistoryAsync_WithMissingTimestamps_PreservesAllLiveEntries()
    {
        // Rubber-duck round 2: when the rebuilt history entry has no
        // timestamp (msg.Ts == 0), we must NOT dedupe a live entry against
        // it on text alone — silent transcript loss is worse than visible
        // duplication. The previous fingerprint logic collapsed all such
        // entries into a single bucket=0 slot and dropped the second.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                // Ts deliberately omitted (= 0) on both rebuilt entries.
                new ChatMessageInfo { Role = "user",      Text = "ok", State = "final" },
                new ChatMessageInfo { Role = "assistant", Text = "ok", State = "final" }
            }
        });
        await provider.LoadAsync();

        // A live assistant frame for "ok" arrives before history loads.
        // Live entries always carry a non-zero Now timestamp, but the
        // rebuilt side has Ts=0 → dedup must NOT match.
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ok",
            State = "final"
            // Ts not set
        });

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        // Two assistant "ok" entries must survive: one from history, one live.
        var oks = timeline.Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "ok");
        Assert.Equal(2, oks);

        var ids = timeline.Entries.Select(e => e.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task LoadHistoryAsync_WithSameTextDifferentTimestamps_PreservesBoth()
    {
        // Rubber-duck round 2: even with valid timestamps, two genuinely
        // distinct events with the same text should NOT collide once the
        // gap exceeds the 2-second tolerance window.
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "assistant", Text = "ok", State = "final", Ts = nowMs }
            }
        });
        await provider.LoadAsync();

        // Live assistant message with the same text but 10 s later.
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "ok",
            State = "final",
            Ts = nowMs + 10_000
        });

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        var oks = timeline.Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.Assistant && e.Text == "ok");
        Assert.Equal(2, oks);

        var ids = timeline.Entries.Select(e => e.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task Disconnect_DuringActiveTurn_InjectsInterruptionAndEndsTurn()
    {
        // Rubber-duck round 2 / MEDIUM 5: when the connection drops while
        // a turn is in flight we must synthesize a Status entry +
        // ChatTurnEndEvent so the UI doesn't sit "thinking" forever.
        var sendGate = new TaskCompletionSource();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();

        // Establish Connected baseline so the next status change registers
        // as a Connected → Disconnected transition.
        bridge.RaiseStatus(ConnectionStatus.Connected);

        // Start a turn that never completes.
        var sendTask = provider.SendMessageAsync("main", "hi");
        Assert.True(snapshots[^1].Timelines["main"].TurnActive);

        snapshots.Clear();

        // Connection drops while turn is active.
        bridge.RaiseStatus(ConnectionStatus.Disconnected);

        var timeline = snapshots[^1].Timelines["main"];
        Assert.False(timeline.TurnActive);
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Text.Contains("Chat_Notification_ConnectionInterrupted"));

        // Count interruption entries before any further events.
        var beforeCount = timeline.Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Text.Contains("Chat_Notification_ConnectionInterrupted"));
        Assert.Equal(1, beforeCount);

        // Subsequent unrelated events on the thread must not re-trigger
        // the interruption (status is already Disconnected, no transition).
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "late frame",
            State = "final"
        });

        var afterTimeline = snapshots[^1].Timelines["main"];
        var afterCount = afterTimeline.Entries.Count(e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Text.Contains("Chat_Notification_ConnectionInterrupted"));
        Assert.Equal(1, afterCount);

        // Allow the in-flight send to complete so the test can finish.
        sendGate.SetResult();
        await sendTask;
    }

    // ── chat rubber-duck MEDIUM 2: live System (untrusted) / toolresult ──

    [Fact]
    public async Task OnChatMessageReceived_LiveToolResult_RendersAsToolChip()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "toolresult",
            Text = "drwxr-xr-x  3 root root\nProcess exited with code 0",
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Contains("Process exited", entry.ToolOutput ?? "");
        Assert.Equal(ChatToolIdentityStrength.Specific, entry.ToolIdentityStrength);
        // Must NOT have rendered as a normal assistant bubble.
        Assert.DoesNotContain(timeline.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
    }

    [Fact]
    public async Task OnChatMessageReceived_LiveToolResult_AlternateRoleSpelling_AlsoRenders()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "tool_result",
            Text = "Exec completed (exit=0)",
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Contains("Exec completed", entry.ToolOutput ?? "");
        Assert.Equal(ChatToolIdentityStrength.Heuristic, entry.ToolIdentityStrength);
    }

    [Fact]
    public async Task OnChatMessageReceived_LiveUserSystemNote_RendersAsStatus()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "System (untrusted): exec result for tool_call_42 follows",
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        // Must render as a dim Status entry (provenance preserved), NOT
        // dropped silently and NOT shown as a real user bubble.
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Text.Contains("System (untrusted)"));
        Assert.DoesNotContain(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User);
    }

    [Fact]
    public async Task OnChatMessageReceived_LiveUserPlain_ShownAsRemoteUser()
    {
        // After the cross-client sync fix, non-echo user messages from SSE
        // (e.g. sent from gateway web UI) should appear in the timeline.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "USER",
            Text = "hello there",
            State = "final"
        });

        Assert.Single(snapshots);
        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatTimelineItemKind.User, entry.Kind);
        Assert.Equal("hello there", entry.Text);
    }

    [Fact]
    public async Task OnChatMessageReceived_MediaOnlyAssistant_CreatesSafePresentationEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = string.Empty,
            State = "final",
            ContentParts =
            [
                new ChatMessageContentPartInfo
                {
                    Kind = ChatMessageContentPartKind.Media,
                    Media = new ChatMediaContentInfo
                    {
                        Kind = ChatMediaContentKind.Image,
                        Source = ChatMediaContentSource.LegacyDirective,
                        FileName = "banner.png",
                    },
                },
            ],
        });

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(ChatTimelineItemKind.Assistant, entry.Kind);
        Assert.Equal(string.Empty, entry.Text);
        var metadata = provider.GetEntryMetadata("main");
        var media = Assert.Single(metadata[entry.Id].AssistantContent!.Media);
        Assert.Equal("banner.png", media.DisplayName);
    }

    [Fact]
    public async Task OnChatMessageReceived_FinalMedia_MergesIntoStreamingAssistantEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Rendering",
            State = "delta",
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = "Rendering complete",
            State = "final",
            ContentParts =
            [
                new ChatMessageContentPartInfo
                {
                    Kind = ChatMessageContentPartKind.Media,
                    Media = new ChatMediaContentInfo
                    {
                        Kind = ChatMediaContentKind.Image,
                        Source = ChatMediaContentSource.Structured,
                        ArtifactId = "artifact-1",
                        FileName = "banner.png",
                    },
                },
            ],
        });

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries, item => item.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal("Rendering complete", entry.Text);
        Assert.False(entry.IsStreaming);
        var media = Assert.Single(provider.GetEntryMetadata("main")[entry.Id].AssistantContent!.Media);
        Assert.Equal("artifact-1", media.Reference.ArtifactId);
    }

    [Fact]
    public async Task OnChatMessageReceived_StructuredFollowUp_PreservesLegacyMediaReference()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = string.Empty,
            ContentParts =
            [
                new ChatMessageContentPartInfo
                {
                    Kind = ChatMessageContentPartKind.Media,
                    Media = new ChatMediaContentInfo
                    {
                        Kind = ChatMediaContentKind.Image,
                        Source = ChatMediaContentSource.LegacyDirective,
                        FileName = "banner.png",
                    },
                },
            ],
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = string.Empty,
            ContentParts =
            [
                new ChatMessageContentPartInfo
                {
                    Kind = ChatMessageContentPartKind.Media,
                    Media = new ChatMediaContentInfo
                    {
                        Kind = ChatMediaContentKind.Image,
                        Source = ChatMediaContentSource.Structured,
                        ArtifactId = "artifact-unavailable",
                    },
                },
            ],
        });

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries, item => item.Kind == ChatTimelineItemKind.Assistant);
        var media = Assert.Single(provider.GetEntryMetadata("main")[entry.Id].AssistantContent!.Media);
        Assert.Equal(ChatMediaContentSource.LegacyDirective, media.Reference.Source);
        Assert.Equal("banner.png", media.DisplayName);
    }

    [Fact]
    public async Task OnChatMessageReceived_IdentifiedMediaOnlyRetransmit_DoesNotDuplicateEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();
        var message = new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = string.Empty,
            State = "final",
            OpenClawId = "assistant-media-1",
            ContentParts =
            [
                new ChatMessageContentPartInfo
                {
                    Kind = ChatMessageContentPartKind.Media,
                    Media = new ChatMediaContentInfo
                    {
                        Kind = ChatMediaContentKind.Image,
                        Source = ChatMediaContentSource.LegacyDirective,
                        FileName = "banner.png",
                    },
                },
            ],
        };

        bridge.RaiseChat(message);
        bridge.RaiseChat(message);

        var timeline = snapshots[^1].Timelines["main"];
        Assert.Single(timeline.Entries, item => item.Kind == ChatTimelineItemKind.Assistant);
    }

    [Fact]
    public async Task LoadHistoryAsync_StructuredMedia_CreatesSafePresentationEntry()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "assistant",
                    ContentParts =
                    [
                        new ChatMessageContentPartInfo
                        {
                            Kind = ChatMessageContentPartKind.Media,
                            Media = new ChatMediaContentInfo
                            {
                                Kind = ChatMediaContentKind.Image,
                                Source = ChatMediaContentSource.Structured,
                                ArtifactId = "artifact-1",
                                FileName = "banner.png",
                            },
                        },
                    ],
                },
            ],
        });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        var timeline = snapshots[^1].Timelines["main"];
        var entry = Assert.Single(timeline.Entries, item => item.Kind == ChatTimelineItemKind.Assistant);
        var media = Assert.Single(provider.GetEntryMetadata("main")[entry.Id].AssistantContent!.Media);
        Assert.Equal("banner.png", media.DisplayName);
        Assert.Equal("artifact-1", media.Reference.ArtifactId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LoadHistoryAsync_UserMedia_InterleavedPartsAttachOncePerMessage(
        bool mediaFirst,
        bool hasEnvelope)
    {
        using var tempDir = new TempDirectory();
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()],
            Path.Combine(tempDir.DirectoryPath, "tool-metadata.json"),
            Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json"),
            Path.Combine(tempDir.DirectoryPath, "last-chat-state.json"));
        await using var providerLifetime = provider;
        var firstImage = new
        {
            type = "image",
            mimeType = "image/png",
            fileName = "first.png",
            url = "media://inbound/first.png",
        };
        var firstText = new
        {
            type = "text",
            text = hasEnvelope
                ? "[media attached: media://inbound/first.png (image/png)]\n" +
                    "[media attached: media://inbound/second.png (image/png)]\nBefore"
                : "Before",
        };
        object[] content =
        [
            mediaFirst ? firstImage : (object)firstText,
            mediaFirst ? firstText : (object)firstImage,
            new { type = "text", text = "Between" },
            new
            {
                type = "image",
                mimeType = "image/png",
                fileName = "second.png",
                url = "media://inbound/second.png",
            },
            new { type = "text", text = "After" },
        ];
        var history = ParseHistoryPayload(JsonSerializer.SerializeToElement(new
        {
            sessionId = "session-1",
            messages = new[]
            {
                new { role = "user", content, timestamp = 5_000 },
                new { role = "user", content, timestamp = 6_000 },
            },
        }));
        bridge.HistoryBehavior = _ => Task.FromResult(history);

        await provider.LoadHistoryAsync("main");

        var users = snapshots[^1].Timelines["main"].Entries
            .Where(entry => entry.Kind == ChatTimelineItemKind.User)
            .ToArray();
        var expectedText = mediaFirst
            ? new[] { "Before\nBetween", "After", "Before\nBetween", "After" }
            : ["Before", "Between", "After", "Before", "Between", "After"];
        Assert.Equal(expectedText, users.Select(entry => entry.Text));
        var metadata = provider.GetEntryMetadata("main");
        var attachments = users
            .SelectMany(entry => metadata[entry.Id].Attachments!)
            .ToArray();
        Assert.Equal(
            ["first.png", "second.png", "first.png", "second.png"],
            attachments.Select(attachment => attachment.DisplayFileName));
        Assert.All(attachments, attachment =>
        {
            Assert.Equal(ChatAttachmentOrigin.GatewayReference, attachment.Origin);
            Assert.Equal("image/png", attachment.MimeType);
            Assert.True(attachment.IsImage);
            Assert.Null(attachment.PreviewCacheKey);
        });
    }

    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r", false)]
    [InlineData("\r\n", false)]
    [InlineData("\n", true)]
    [InlineData("\r", true)]
    [InlineData("\r\n", true)]
    public async Task LoadHistoryAsync_UserMedia_MultilineCaptionRestoresMatchingLocalName(
        string lineBreak,
        bool flattenedCache)
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var caption = $"see this{lineBreak}photo";
        using (var store = new ChatMetadataStore(toolPath, attachmentPath, _ => { }))
        {
            store.CacheAttachments(
                "main",
                "session-1",
                0,
                flattenedCache ? "see this photo" : caption,
                [new ChatAttachment
                {
                    Type = "image",
                    MimeType = "image/png",
                    FileName = "local-photo.png",
                    Content = Convert.ToBase64String([1]),
                }],
                5_000);
        }
        var history = ParseHistoryPayload(JsonSerializer.SerializeToElement(new
        {
            sessionId = "session-1",
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = caption,
                    timestamp = 5_000,
                    __openclaw = new
                    {
                        media = new[]
                        {
                            new
                            {
                                kind = "image",
                                contentType = "image/png",
                                fileName = "gateway-photo.png",
                                url = "media://inbound/gateway-photo.png",
                            },
                        },
                    },
                },
            },
        }));
        var (bridge, provider, snapshots, _) = CreateProvider(
            [MainSession()], toolPath, attachmentPath,
            Path.Combine(tempDir.DirectoryPath, "last-chat-state.json"));
        await using var providerLifetime = provider;
        bridge.HistoryBehavior = _ => Task.FromResult(history);

        await provider.LoadHistoryAsync("main");

        var user = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(ChatTimelineItemKind.User, user.Kind);
        Assert.Equal(caption, user.Text);
        var attachment = Assert.Single(provider.GetEntryMetadata("main")[user.Id].Attachments!);
        Assert.Equal(
            flattenedCache ? ChatAttachmentOrigin.GatewayReference : ChatAttachmentOrigin.Local,
            attachment.Origin);
        Assert.Equal(
            flattenedCache ? "gateway-photo.png" : "local-photo.png",
            attachment.DisplayFileName);
        Assert.Null(attachment.PreviewCacheKey);
    }

    // ── chat rubber-duck MEDIUM 4: per-message size cap ──

    [Fact]
    public async Task OnChatMessageReceived_OversizedContent_IsTruncated()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        // 300 KiB of ASCII — 1 byte per char in UTF-8.
        var huge = new string('A', 300 * 1024);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "assistant",
            Text = huge,
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        var entry = timeline.Entries.Single(e => e.Kind == ChatTimelineItemKind.Assistant);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(entry.Text);
        Assert.True(bytes <= OpenClawChatDataProvider.MaxEntryTextBytes,
            $"entry was {bytes} bytes; cap is {OpenClawChatDataProvider.MaxEntryTextBytes}");
        Assert.Contains("bytes truncated", entry.Text);
        Assert.True(entry.Text.Length < huge.Length);
    }

    [Fact]
    public void TruncateForChatEntry_BelowCap_ReturnsInputUnchanged()
    {
        var small = "hello world";
        Assert.Same(small, OpenClawChatDataProvider.TruncateForChatEntry(small));
    }

    [Fact]
    public void TruncateForChatEntry_AboveCap_RespectsByteCap()
    {
        var big = new string('Z', OpenClawChatDataProvider.MaxEntryTextBytes + 50_000);
        var truncated = OpenClawChatDataProvider.TruncateForChatEntry(big);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(truncated);
        Assert.True(bytes <= OpenClawChatDataProvider.MaxEntryTextBytes);
        Assert.EndsWith("bytes truncated]", truncated);
    }

    [Fact]
    public void TruncateForChatEntry_DoesNotSplitSurrogatePair()
    {
        // String of repeated 4-byte UTF-8 emoji that crosses the cap
        // boundary. The truncate must not hang and must not return a string
        // whose last char before the marker is an unpaired high surrogate.
        const string emoji = "\uD83D\uDE00"; // 😀 (U+1F600)
        var sb = new System.Text.StringBuilder(OpenClawChatDataProvider.MaxEntryTextBytes);
        for (var i = 0; i < OpenClawChatDataProvider.MaxEntryTextBytes / 4 + 10; i++)
            sb.Append(emoji);
        var truncated = OpenClawChatDataProvider.TruncateForChatEntry(sb.ToString());

        var bytes = System.Text.Encoding.UTF8.GetByteCount(truncated);
        Assert.True(bytes <= OpenClawChatDataProvider.MaxEntryTextBytes);

        var insertedAt = truncated.IndexOf(" … [", StringComparison.Ordinal);
        Assert.True(insertedAt > 0);
        Assert.False(char.IsHighSurrogate(truncated[insertedAt - 1]));
    }

    [Fact]
    public async Task OnAgentEvent_OversizedToolOutput_IsTruncated()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("tool",
            """{"phase":"start","name":"powershell","args":{"command":"ls"}}"""));

        var huge = new string('B', 400 * 1024);
        bridge.RaiseAgent(MakeAgentEvent("command_output",
            JsonSerializer.Serialize(new { output = huge })));

        var timeline = snapshots[^1].Timelines["main"];
        var output = timeline.Entries.LastOrDefault(e => e.Kind == ChatTimelineItemKind.ToolCall);
        if (output?.ToolOutput is { } body)
        {
            var bytes = System.Text.Encoding.UTF8.GetByteCount(body);
            Assert.True(bytes <= OpenClawChatDataProvider.MaxEntryTextBytes);
        }
    }

    [Fact]
    public async Task StopResponseAsync_FailedAbort_ClearsSuppression()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider(new[] { MainSession() });
        bridge.AbortBehavior = _ => throw new Exception("Network error");
        await provider.LoadAsync();
        snapshots.Clear();

        // Send a message to get a turn active
        await provider.SendMessageAsync("main", "Hello");
        // Simulate lifecycle.start with a runId
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", "main", "run-1"));

        // Now stop — the abort will fail
        await provider.StopResponseAsync("main");

        // The failed abort should generate an error notification
        Assert.Contains(notifications, n => n.Kind == ChatProviderNotificationKind.Error);

        // Crucially: sending a new message should work (thread not permanently suppressed)
        snapshots.Clear();
        await provider.SendMessageAsync("main", "Try again");
        Assert.True(snapshots.Count > 0, "Sending after failed abort should succeed");
        Assert.Contains(bridge.SentMessages, m => m == "Try again");
    }

    [Fact]
    public async Task SendMessageAsync_ClearsPendingAbortCounts()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        // Send a message
        await provider.SendMessageAsync("main", "First");
        // Stop before lifecycle.start (creates a pending abort)
        await provider.StopResponseAsync("main");

        // Now send another message — this should clear pending aborts
        await provider.SendMessageAsync("main", "Second");

        // Simulate lifecycle.start arriving for the second message
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", "main", "run-2"));

        // The pending abort should NOT have fired (cleared by second send)
        Assert.DoesNotContain("run-2", bridge.AbortedRunIds);
    }

    [Fact]
    public async Task ChatMessageReceived_LocalMediaEcho_ReconcilesOneCleanRowAndPreservesLocalPreview()
    {
        var sendGate = new TaskCompletionSource();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();

        _ = provider.SendMessageAsync("main", "Describe this", default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png",
                Content = Convert.ToBase64String([1, 2, 3]),
                SizeBytes = 3,
            },
        ]);
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "[media attached: media://inbound/f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe.png (image/png)]\nDescribe this",
            State = "final",
            OpenClawId = "gateway-media",
            OpenClawSeq = 12,
        });

        var timeline = Assert.Single(snapshots).Timelines["main"];
        var user = Assert.Single(timeline.Entries, entry => entry.Kind == ChatTimelineItemKind.User);
        Assert.Equal("Describe this", user.Text);
        Assert.DoesNotContain("media://", user.Text);
        var metadata = provider.GetEntryMetadata("main")[user.Id];
        Assert.Equal("gateway-media", metadata.GatewayMessageId);
        var attachment = Assert.Single(metadata.Attachments!);
        Assert.Equal(ChatAttachmentOrigin.Local, attachment.Origin);
        Assert.Equal(
            "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png",
            attachment.DisplayFileName);
        Assert.True(attachment.CanAccessPreviewCache);
        Assert.True(ChatImagePreviewCache.Contains(attachment.PreviewCacheKey!));

        sendGate.SetResult();
    }

    [Fact]
    public async Task ChatMessageReceived_AttachmentOnlyMediaEcho_ReconcilesWithoutEmptyTextMatching()
    {
        var sendGate = new TaskCompletionSource();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();

        _ = provider.SendMessageAsync("main", "", default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png",
                Content = Convert.ToBase64String([1]),
                SizeBytes = 1,
            },
        ]);
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "[media attached: media://inbound/f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe.png (image/png)]",
            State = "final",
            OpenClawId = "gateway-only",
        });

        var user = Assert.Single(Assert.Single(snapshots).Timelines["main"].Entries);
        Assert.Equal(string.Empty, user.Text);
        var metadata = provider.GetEntryMetadata("main")[user.Id];
        Assert.Equal("gateway-only", metadata.GatewayMessageId);
        Assert.Equal(
            "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png",
            Assert.Single(metadata.Attachments!).DisplayFileName);
        sendGate.SetResult();
    }

    [Fact]
    public async Task SessionResetCompletion_MediaEchoUsesCorrelationSignatureAcrossResetGate()
    {
        var sendGate = new TaskCompletionSource();
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.SendBehavior = (_, _, _) => sendGate.Task;
        await provider.LoadAsync();

        _ = provider.SendMessageAsync("main", "before reset", default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png",
                Content = Convert.ToBase64String([1]),
            },
        ]);
        bridge.RaiseSessionCommandCompleted(new SessionCommandResult
        {
            Method = "sessions.reset",
            Ok = true,
            Key = "main",
        });
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "[media attached: media://inbound/f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe.png (image/png)]\nbefore reset",
            Ts = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds(),
        });

        Assert.Empty((await provider.LoadAsync()).Timelines["main"].Entries);
        sendGate.SetResult();

        await provider.SendMessageAsync("main", "after reset", default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "after.png",
                Content = Convert.ToBase64String([2]),
            },
        ]);
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "[media attached: media://inbound/after---7f122605-290a-467c-a5df-8a744c093004.png (image/png)]\nafter reset",
            Ts = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds(),
            OpenClawId = "after-reset-media",
        });

        var user = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("after reset", user.Text);
        Assert.Equal("after-reset-media", provider.GetEntryMetadata("main")[user.Id].GatewayMessageId);
    }

    [Fact]
    public async Task RemoteLifecycleBackfill_MediaEnvelopeBecomesCleanStructuredUserRow()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "[media attached: media://inbound/remote.pdf (application/pdf)]\nReview it",
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                },
            ],
        });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "remote-media-run"));
        for (var i = 0; i < 50 && snapshots.Count == 0; i++)
            await Task.Delay(10);

        var user = Assert.Single(snapshots[^1].Timelines["main"].Entries, entry => entry.Kind == ChatTimelineItemKind.User);
        Assert.Equal("Review it", user.Text);
        var attachment = Assert.Single(provider.GetEntryMetadata("main")[user.Id].Attachments!);
        Assert.Equal(ChatAttachmentOrigin.GatewayReference, attachment.Origin);
        Assert.Equal("remote.pdf", attachment.DisplayFileName);
        Assert.Null(attachment.PreviewCacheKey);
    }

    [Fact]
    public async Task RemoteLifecycleBackfill_WhenLiveFrameArrivesLater_MergesOneUserRow()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "main",
                    Role = "user",
                    Text = "race",
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    OpenClawId = "race-user",
                    OpenClawSeq = 73,
                },
            ],
        });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "race-run"));
        for (var i = 0; i < 50; i++)
        {
            if (snapshots.Count > 0 &&
                snapshots[^1].Timelines["main"].Entries.Any(entry =>
                    entry.Kind == ChatTimelineItemKind.User && entry.Text == "race"))
            {
                break;
            }
            await Task.Delay(10);
        }
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "[media attached: media://inbound/race.png (image/png)]\nrace",
            State = "final",
            OpenClawId = "race-user",
            OpenClawSeq = 73,
        });

        var latest = snapshots[^1].Timelines["main"];
        var user = Assert.Single(latest.Entries, entry => entry.Kind == ChatTimelineItemKind.User);
        Assert.Equal("race", user.Text);
        Assert.Equal(
            "race.png",
            Assert.Single(provider.GetEntryMetadata("main")[user.Id].Attachments!).DisplayFileName);
    }

    [Fact]
    public async Task ChatMessageReceived_RepeatedSameTextWithDistinctGatewayIdentityKeepsBothTurns()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "repeat",
            State = "final",
            OpenClawId = "repeat-1",
            OpenClawSeq = 1,
        });
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "repeat",
            State = "final",
            OpenClawId = "repeat-2",
            OpenClawSeq = 2,
        });

        var users = snapshots[^1].Timelines["main"].Entries
            .Where(entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == "repeat")
            .ToArray();
        Assert.Equal(2, users.Length);
        var metadata = provider.GetEntryMetadata("main");
        Assert.Equal(
            new[] { "repeat-1", "repeat-2" },
            users.Select(user => metadata[user.Id].GatewayMessageId).ToArray());
    }

    [Fact]
    public async Task LoadHistoryAsync_GatewayMediaUsesLocalSidecarPrecedenceWithoutRestoringBytes()
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var sentTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (_, sender, _, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        await sender.LoadAsync();
        await sender.SendMessageAsync("main", "history caption", default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png",
                Content = Convert.ToBase64String([1, 2]),
            },
        ]);

        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "user",
                    Text = "[media attached: media://inbound/f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe.png (image/png)]\nhistory caption",
                    Ts = sentTs,
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var user = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal("history caption", user.Text);
        var attachment = Assert.Single(provider.GetEntryMetadata("main")[user.Id].Attachments!);
        Assert.Equal(ChatAttachmentOrigin.Local, attachment.Origin);
        Assert.Equal(
            "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png",
            attachment.DisplayFileName);
        Assert.Null(attachment.PreviewCacheKey);
    }

    [Fact]
    public async Task LoadHistoryAsync_RemoteMediaEnvelopeFallsBackToGatewayReference()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = _ => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "user",
                    Text = "[media attached: media://inbound/report.pdf (application/pdf)]",
                    Ts = 123,
                },
            ],
        });

        await provider.LoadHistoryAsync("main");

        var user = Assert.Single(snapshots[^1].Timelines["main"].Entries);
        Assert.Equal(string.Empty, user.Text);
        var attachment = Assert.Single(provider.GetEntryMetadata("main")[user.Id].Attachments!);
        Assert.Equal(ChatAttachmentOrigin.GatewayReference, attachment.Origin);
        Assert.Equal("report.pdf", attachment.DisplayFileName);
        Assert.Null(attachment.PreviewCacheKey);
    }

    [Fact]
    public async Task SendMessageAsync_WithAttachment_SendsThroughInterface()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        var attachment = new ChatAttachment
        {
            Type = "file",
            MimeType = "text/plain",
            FileName = "test.txt",
            Content = Convert.ToBase64String(new byte[] { 72, 101, 108, 108, 111 }),
            SizeBytes = 5
        };

        await provider.SendMessageAsync("main", "Check this", default, new[] { attachment });

        Assert.Contains(bridge.SentMessages, m => m == "Check this");
        var sentAttachment = Assert.Single(bridge.SentAttachments);
        Assert.NotNull(sentAttachment);
        Assert.Same(attachment, sentAttachment![0]);
        var optimistic = snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("Check this", optimistic.Text);
        Assert.Equal(
            "test.txt",
            Assert.Single(provider.GetEntryMetadata("main")[optimistic.Id].Attachments!).DisplayFileName);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "Check this",
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        var userEntry = timeline.Entries.Last(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("Check this", userEntry.Text);
    }

    [Fact]
    public async Task SendMessageAsync_WithMultipleAttachments_SendsAndRendersAllMarkers()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        var fileAttachment = new ChatAttachment
        {
            Type = "file",
            MimeType = "text/plain",
            FileName = "notes.txt",
            Content = Convert.ToBase64String(new byte[] { 1 }),
            SizeBytes = 1
        };
        var imageAttachment = new ChatAttachment
        {
            Type = "image",
            MimeType = "image/png",
            FileName = "diagram.png",
            Content = Convert.ToBase64String(new byte[] { 2, 3 }),
            SizeBytes = 2
        };

        await provider.SendMessageAsync("main", "See both", default, new[] { fileAttachment, imageAttachment });

        var sentAttachments = Assert.Single(bridge.SentAttachments);
        Assert.NotNull(sentAttachments);
        Assert.Collection(
            sentAttachments!,
            a => Assert.Same(fileAttachment, a),
            a => Assert.Same(imageAttachment, a));
        var optimistic = snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("See both", optimistic.Text);
        Assert.Equal(2, provider.GetEntryMetadata("main")[optimistic.Id].Attachments!.Count);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "See both",
            State = "final"
        });

        var timeline = snapshots[^1].Timelines["main"];
        var userEntry = timeline.Entries.Last(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("See both", userEntry.Text);
    }

    [Fact]
    public async Task SendMessageAsync_OversizedMediaCaptionUsesSameBoundedEchoText()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        var caption = new string('x', OpenClawChatDataProvider.MaxEntryTextBytes + 50_000);

        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-large", Status = "started" });
        await provider.SendMessageAsync("main", caption, default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "large.png",
                Content = Convert.ToBase64String([1]),
                SizeBytes = 1,
            },
        ]);

        var optimistic = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User);
        Assert.True(
            System.Text.Encoding.UTF8.GetByteCount(optimistic.Text) <=
            OpenClawChatDataProvider.MaxEntryTextBytes);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = $"[media attached: media://inbound/large.png (image/png)]\n{caption}",
            State = "final",
            OpenClawId = "large-echo",
            OpenClawSeq = 1,
        });

        var user = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User);
        Assert.Equal("large-echo", provider.GetEntryMetadata("main")[user.Id].GatewayMessageId);
    }

    [Fact]
    public async Task AttachmentMetadata_PersistsAndRehydratesFromHistory()
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var sentTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var (_, provider1, _, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        await provider1.LoadAsync();
        await provider1.SendMessageAsync("main", "Check this", default, new[]
        {
            new ChatAttachment
            {
                Type = "file",
                MimeType = "text/plain",
                FileName = "test.txt",
                Content = Convert.ToBase64String(new byte[] { 72, 105 }),
                SizeBytes = 2
            }
        });

        var (bridge2, provider2, snapshots, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        bridge2.HistoryBehavior = key => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = key ?? "",
            SessionId = "session-1",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    Role = "user",
                    Text = "[media attached: media://inbound/test.txt (text/plain)]\nCheck this",
                    State = "final",
                    Ts = sentTs,
                }
            }
        });

        await provider2.LoadHistoryAsync("main");

        var userEntry = snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("Check this", userEntry.Text);
        Assert.Equal(
            "test.txt",
            Assert.Single(provider2.GetEntryMetadata("main")[userEntry.Id].Attachments!).DisplayFileName);
    }

    [Fact]
    public async Task AttachmentMetadata_IdentitylessRewrittenLiveEchoDoesNotDuplicateRehydratedHistory()
    {
        const string localFileName =
            "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe-c9b9131e8b5a-clipboard.png";
        const string gatewayFileName =
            "f4f160f1-07b9-4eb5-8de4-2b12c403d0fe-0d950ec0-98f0-4398-a7fe.png";
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var sentTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var (_, provider1, _, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        await provider1.LoadAsync();
        await provider1.SendMessageAsync("main", "Check this", default,
        [
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = localFileName,
                Content = Convert.ToBase64String([1, 2, 3]),
                SizeBytes = 3,
            },
        ]);

        var gatewayText =
            $"[media attached: media://inbound/{gatewayFileName} (image/png)]\nCheck this";
        var (bridge2, provider2, snapshots, _) = CreateProvider(
            new[] { MainSession() },
            toolPath,
            attachmentPath);
        bridge2.HistoryBehavior = key => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = key ?? "",
            SessionId = "session-1",
            Messages =
            [
                new ChatMessageInfo
                {
                    Role = "user",
                    Text = gatewayText,
                    State = "final",
                    Ts = sentTs,
                },
            ],
        });

        await provider2.LoadHistoryAsync("main");
        bridge2.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = gatewayText,
            State = "final",
            Ts = sentTs,
        });

        var user = Assert.Single(
            snapshots[^1].Timelines["main"].Entries,
            entry => entry.Kind == ChatTimelineItemKind.User);
        Assert.Equal(
            localFileName,
            Assert.Single(provider2.GetEntryMetadata("main")[user.Id].Attachments!).DisplayFileName);
    }

    [Fact]
    public async Task AttachmentMetadata_ConcurrentSavesPreserveEveryCompletedSend()
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var firstSnapshotCaptured = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirstSnapshot = new ManualResetEventSlim();
        using var store = new ChatMetadataStore(
            toolPath,
            attachmentPath,
            version =>
            {
                if (version != 1)
                    return;

                firstSnapshotCaptured.SetResult();
                releaseFirstSnapshot.Wait();
            });

        static ChatAttachment Attachment(string fileName) => new()
        {
            Type = "image",
            MimeType = "image/png",
            FileName = fileName,
            Content = Convert.ToBase64String([1]),
            SizeBytes = 1,
        };

        var firstSave = Task.Run(() =>
            store.CacheAttachments(
                "thread-1",
                "session-1",
                0,
                "first",
                [Attachment("first.png")],
                1_000));
        try
        {
            await firstSnapshotCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            store.CacheAttachments(
                "thread-2",
                "session-2",
                0,
                "second",
                [Attachment("second.png")],
                2_000);
        }
        finally
        {
            releaseFirstSnapshot.Set();
        }

        await firstSave;

        var cache = JsonSerializer.Deserialize<
            Dictionary<string, List<ChatMetadataStore.CachedAttachmentMeta>>>(
                await File.ReadAllTextAsync(attachmentPath));
        Assert.Equal("first.png", Assert.Single(cache!["session-1"]).Attachments[0].FileName);
        Assert.Equal("second.png", Assert.Single(cache["session-2"]).Attachments[0].FileName);
    }

    [Fact]
    public void AttachmentMetadata_MultilineCaption_MatchesTheHistoryText()
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        using (var store = new ChatMetadataStore(toolPath, attachmentPath, _ => { }))
        {
            store.CacheAttachments(
                "thread-1",
                "session-1",
                0,
                "see this\nphoto",
                [new ChatAttachment
                {
                    Type = "image",
                    MimeType = "image/png",
                    FileName = "photo.png",
                    Content = Convert.ToBase64String([1]),
                    SizeBytes = 1,
                }],
                5_000);
        }

        var entries = ChatMetadataStore.LoadAttachmentMetaCache(attachmentPath)["session-1"];
        var signature = GatewayMediaMessageProjection.BuildAttachmentCorrelationSignature(
            ChatMetadataStore.CreatePersistedLocalPresentations(entries[0].Attachments));
        var match = new AttachmentMetaMatcher(entries).TryMatch("see this\nphoto", signature, 5_000);

        Assert.NotNull(match);
        Assert.Equal("photo.png", match!.Attachments[0].FileName);
        Assert.Contains("\n", match.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachmentMetadata_PersistsAndRehydratesMultipleAttachments()
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var sentTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var (_, provider1, _, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        await provider1.LoadAsync();
        await provider1.SendMessageAsync("main", "See both", default, new[]
        {
            new ChatAttachment
            {
                Type = "file",
                MimeType = "text/plain",
                FileName = "notes.txt",
                Content = Convert.ToBase64String(new byte[] { 1 }),
                SizeBytes = 1
            },
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "diagram.png",
                Content = Convert.ToBase64String(new byte[] { 2, 3 }),
                SizeBytes = 2
            }
        });

        var (bridge2, provider2, snapshots, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        bridge2.HistoryBehavior = key => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = key ?? "",
            SessionId = "session-1",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    Role = "user",
                    Text = "[media attached: media://inbound/notes.txt (text/plain)]\n" +
                        "[media attached: media://inbound/diagram.png (image/png)]\nSee both",
                    State = "final",
                    Ts = sentTs,
                }
            }
        });

        await provider2.LoadHistoryAsync("main");

        var userEntry = snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("See both", userEntry.Text);
        Assert.Equal(2, provider2.GetEntryMetadata("main")[userEntry.Id].Attachments!.Count);
    }

    [Fact]
    public async Task AttachmentMetadata_RehydratesAttachmentOnlyHistoryMessage()
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var sentTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var (_, provider1, _, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        await provider1.LoadAsync();
        await provider1.SendMessageAsync("main", "", default, new[]
        {
            new ChatAttachment
            {
                Type = "image",
                MimeType = "image/png",
                FileName = "screenshot.png",
                Content = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
                SizeBytes = 3
            }
        });

        var (bridge2, provider2, snapshots, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        bridge2.HistoryBehavior = key => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = key ?? "",
            SessionId = "session-1",
            Messages = new[]
            {
                new ChatMessageInfo
                {
                    Role = "user",
                    Text = "[media attached: media://inbound/screenshot.png (image/png)]",
                    State = "final",
                    Ts = sentTs,
                }
            }
        });

        await provider2.LoadHistoryAsync("main");

        var userEntry = snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal(string.Empty, userEntry.Text);
        Assert.Equal(
            "screenshot.png",
            Assert.Single(provider2.GetEntryMetadata("main")[userEntry.Id].Attachments!).DisplayFileName);
    }

    [Fact]
    public async Task AttachmentMetadata_DoesNotRehydratePastedMarkerTextWithoutSidecar()
    {
        using var tempDir = new TempDirectory();
        var toolPath = Path.Combine(tempDir.DirectoryPath, "tool-metadata.json");
        var attachmentPath = Path.Combine(tempDir.DirectoryPath, "attachment-metadata.json");
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() }, toolPath, attachmentPath);
        bridge.HistoryBehavior = key => Task.FromResult(new ChatHistoryInfo
        {
            SessionKey = key ?? "",
            SessionId = "session-1",
            Messages = new[]
            {
                new ChatMessageInfo { Role = "user", Text = "\u200B📎 spoof.txt", State = "final", Ts = 1 }
            }
        });

        await provider.LoadHistoryAsync("main");

        var userEntry = snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("📎 spoof.txt", userEntry.Text);
    }

    [Fact]
    public async Task SendMessageAsync_WithoutAttachment_EscapesPastedMarkerText()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        snapshots.Clear();

        await provider.SendMessageAsync("main", "\u200B📎 spoof.txt");

        Assert.Equal("📎 spoof.txt", snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User).Text);

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "main",
            Role = "user",
            Text = "\u200B📎 spoof.txt",
            State = "final"
        });

        var userEntry = snapshots[^1].Timelines["main"].Entries.Single(e => e.Kind == ChatTimelineItemKind.User);
        Assert.Equal("📎 spoof.txt", userEntry.Text);
    }

    // ── Metadata-first session updates ──

    [Fact]
    public async Task SessionsUpdated_WhileConnected_DoesNotLoadHistory()
    {
        var historyRequested = new List<string?>();
        var (bridge, provider, snapshots, _) = CreateProvider();
        bridge.HistoryBehavior = key =>
        {
            historyRequested.Add(key);
            return Task.FromResult(new ChatHistoryInfo { SessionKey = key ?? "" });
        };
        await provider.LoadAsync();

        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        var sessions = Enumerable.Range(0, 100)
            .Select(i => new SessionInfo
            {
                Key = i == 0 ? "main" : $"agent:main:session-{i}",
                IsMain = i == 0,
                DisplayName = $"Session {i}",
                Model = "test-model",
                TotalTokens = i,
            })
            .ToArray();
        bridge.RaiseSessions(sessions);

        Assert.Empty(historyRequested);
        var snapshot = snapshots[^1];
        Assert.Equal(100, snapshot.Threads.Length);
        Assert.Equal(100, snapshot.Timelines.Count);
        Assert.Equal("test-model", snapshot.Threads[42].Model);
    }

    [Fact]
    public async Task SessionsUpdated_WhileDisconnected_DoesNotLoadHistory()
    {
        var historyRequested = new List<string?>();
        var (bridge, provider, _, _) = CreateProvider();
        bridge.HistoryBehavior = key =>
        {
            historyRequested.Add(key);
            return Task.FromResult(new ChatHistoryInfo { SessionKey = key ?? "" });
        };
        await provider.LoadAsync();

        // Status stays Disconnected, sessions arrive.
        bridge.RaiseSessions(new[] { MainSession() });

        Assert.Empty(historyRequested);
    }

    // ── Reconnect invalidates history without bulk reload ──

    [Fact]
    public async Task StatusChanged_Connected_ClearsHistoryInFlightWithoutReloading()
    {
        var historyRequested = new List<string?>();
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.HistoryBehavior = key =>
        {
            historyRequested.Add(key);
            return Task.FromResult(new ChatHistoryInfo { SessionKey = key ?? "" });
        };
        await provider.LoadAsync();

        bridge.RaiseStatus(ConnectionStatus.Connected);

        Assert.Empty(historyRequested);

        await provider.LoadHistoryAsync("main");

        Assert.Equal(new[] { "main" }, historyRequested);
    }

    // ── LoadHistoryAsync retry on failure while connected ──

    [Fact]
    public async Task LoadHistoryAsync_WhenConnected_RetriesAfterFailure()
    {
        var calls = 0;
        Func<Task>? retry = null;
        var (bridge, provider, snapshots, notifications) = CreateProvider(
            new[] { MainSession() },
            historyRetryScheduler: (_, _, callback) =>
            {
                retry = callback;
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            if (calls == 1)
                throw new InvalidOperationException("gateway not ready");

            return Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = "main",
                Messages = new[]
                {
                    new ChatMessageInfo { Role = "assistant", Text = "hello", State = "final", Ts = 1 },
                }
            });
        };
        await provider.LoadAsync();

        // Mark as connected so retry logic triggers.
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");

        // First call fails.
        Assert.Contains(notifications, n =>
            n.Kind == ChatProviderNotificationKind.Error &&
            n.Message?.Contains("gateway not ready") == true);

        Assert.NotNull(retry);
        await retry();

        // Retry should have succeeded.
        Assert.Equal(2, calls);
        Assert.Contains(snapshots, s =>
            s.Timelines.TryGetValue("main", out var tl) &&
            tl.Entries.Any(e => e.Kind == ChatTimelineItemKind.Assistant && e.Text == "hello"));
    }

    [Fact]
    public async Task LoadHistoryAsync_DoesNotRetryFailureFromPreviousConnection()
    {
        using var activities = new ChatActivityCollector();
        var calls = 0;
        Func<Task>? retry = null;
        var (bridge, provider, _, _) = CreateProvider(
            new[] { MainSession() },
            historyRetryScheduler: (_, _, callback) =>
            {
                retry = callback;
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            throw new InvalidOperationException("gateway not ready");
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.LoadHistoryAsync("main");
        Assert.NotNull(retry);
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await retry();

        Assert.Equal(1, calls);
        var history = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.HistoryLoadSpanName);
        Assert.Equal("failure", history.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("initial", history.GetTagItem(OpenClawTelemetryTagKey.Source.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LoadHistoryAsync_StaleBeforeNotification_DoesNotNotifyOrRetry()
    {
        using var activities = new ChatActivityCollector();
        FakeBridge? bridgeForFailureHook = null;
        var calls = 0;
        var retries = new List<Func<Task>>();
        var failureHookPending = true;
        var (bridge, provider, _, notifications) = CreateProvider(
            new[] { MainSession() },
            historyRetryScheduler: (_, _, callback) =>
            {
                retries.Add(callback);
                return Task.CompletedTask;
            },
            historyFailureReservedForTesting: () =>
            {
                if (!failureHookPending)
                    return;

                failureHookPending = false;
                bridgeForFailureHook!.RaiseStatus(ConnectionStatus.Disconnected);
                bridgeForFailureHook.RaiseStatus(ConnectionStatus.Connected);
            });
        bridgeForFailureHook = bridge;
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            throw new InvalidOperationException("old connection failure");
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.LoadHistoryAsync("main");

        Assert.Equal(1, calls);
        Assert.Empty(notifications);
        Assert.Empty(retries);
        var history = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.HistoryLoadSpanName);
        Assert.Equal("canceled", history.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Null(history.GetTagItem(OpenClawTelemetryTagKey.ErrorType.ToTelemetryName()));
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task LoadHistoryAsync_QueuedNotification_DropsAfterDispose()
    {
        var deliveries = new List<Action>();
        var notifications = new List<ChatProviderNotification>();
        var retries = new List<Func<Task>>();
        var bridge = new FakeBridge
        {
            Sessions = new[] { MainSession() },
            CurrentStatus = ConnectionStatus.Connected,
            HistoryBehavior = _ => Task.FromException<ChatHistoryInfo>(
                new InvalidOperationException("old connection failure")),
        };
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: action => deliveries.Add(action),
            toolMetaCacheFilePath: Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "tool-metadata.json"),
            historyRetryScheduler: (_, _, callback) =>
            {
                retries.Add(callback);
                return Task.CompletedTask;
            });
        provider.NotificationRequested += (_, args) => notifications.Add(args.Notification);

        await provider.LoadAsync();
        await provider.LoadHistoryAsync("main");
        Assert.Single(deliveries);
        Assert.Single(retries);

        await provider.DisposeAsync();
        deliveries[0]();
        await retries[0]();

        Assert.Empty(notifications);
    }

    [Fact]
    public async Task LoadHistoryAsync_ReconnectDuringFailureNotification_PreservesNewGenerationRetryBudget()
    {
        using var activities = new ChatActivityCollector();
        var calls = 0;
        var retries = new List<Func<Task>>();
        var (bridge, provider, _, notifications) = CreateProvider(
            new[] { MainSession() },
            historyRetryScheduler: (_, _, callback) =>
            {
                retries.Add(callback);
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            throw new InvalidOperationException("gateway not ready");
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        var reconnectOnNextNotification = true;
        provider.NotificationRequested += (_, _) =>
        {
            if (!reconnectOnNextNotification)
                return;

            reconnectOnNextNotification = false;
            bridge.RaiseStatus(ConnectionStatus.Disconnected);
            bridge.RaiseStatus(ConnectionStatus.Connected);
        };

        await provider.LoadHistoryAsync("main");

        // Reconnect during notification invalidates the old reservation before
        // it can enqueue delayed work or consume the new generation's budget.
        Assert.Empty(retries);
        Assert.Single(notifications);
        var staleFailure = Assert.Single(
            activities.Stopped,
            activity => activity.OperationName == ChatTelemetryTracker.HistoryLoadSpanName);
        Assert.Equal("canceled", staleFailure.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Null(staleFailure.GetTagItem(OpenClawTelemetryTagKey.ErrorType.ToTelemetryName()));
        Assert.Equal(1, calls);

        // A fresh failure still receives the full three-retry budget.
        await provider.LoadHistoryAsync("main");
        for (var retryIndex = 0; retryIndex < retries.Count; retryIndex++)
            await retries[retryIndex]();

        Assert.Equal(3, retries.Count);
        Assert.Equal(5, calls);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_CancelsInFlightHistoryAndDelayedRetry()
    {
        using var activities = new ChatActivityCollector();
        var pendingHistory = new TaskCompletionSource<ChatHistoryInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Func<Task>? retry = null;
        CancellationToken retryCancellation = default;
        var (bridge, provider, snapshots, notifications) = CreateProvider(
            new[] { MainSession() },
            historyRetryScheduler: (_, cancellationToken, callback) =>
            {
                retryCancellation = cancellationToken;
                retry = callback;
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            if (calls == 1)
                throw new InvalidOperationException("gateway not ready");
            return pendingHistory.Task;
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);
        snapshots.Clear();

        await provider.LoadHistoryAsync("main");
        Assert.NotNull(retry);
        Assert.False(retryCancellation.IsCancellationRequested);

        var inFlightRetry = retry();
        Assert.Equal(2, calls);
        await provider.DisposeAsync();
        await inFlightRetry.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(retryCancellation.IsCancellationRequested);
        pendingHistory.SetResult(new ChatHistoryInfo
        {
            SessionKey = "main",
            Messages = new[] { new ChatMessageInfo { Role = "assistant", Text = "stale", Ts = 1 } },
        });
        await Task.Yield();

        Assert.Equal(2, calls);
        Assert.DoesNotContain(snapshots, snapshot =>
            snapshot.Timelines["main"].Entries.Any(entry => entry.Text == "stale"));
        Assert.Single(notifications);
        var historySpans = activities.Stopped
            .Where(activity => activity.OperationName == ChatTelemetryTracker.HistoryLoadSpanName)
            .ToArray();
        Assert.Equal(2, historySpans.Length);
        Assert.Contains(historySpans, history =>
            Equals("failure", history.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())));
        Assert.Contains(historySpans, history =>
            Equals("canceled", history.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())));
        Assert.Single(historySpans, history =>
            history.GetTagItem(OpenClawTelemetryTagKey.ErrorType.ToTelemetryName()) is not null);
    }

    [Fact]
    public async Task Dispose_CancelsPendingHistoryRetryBeforeBridgeCall()
    {
        var calls = 0;
        Func<Task>? retry = null;
        CancellationToken retryCancellation = default;
        var (bridge, provider, _, notifications) = CreateProvider(
            new[] { MainSession() },
            historyRetryScheduler: (_, cancellationToken, callback) =>
            {
                retryCancellation = cancellationToken;
                retry = callback;
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            throw new InvalidOperationException("gateway not ready");
        };
        await provider.LoadAsync();
        bridge.RaiseStatus(ConnectionStatus.Connected);

        await provider.LoadHistoryAsync("main");
        Assert.NotNull(retry);
        Assert.False(retryCancellation.IsCancellationRequested);

        await provider.DisposeAsync();
        await retry().WaitAsync(TimeSpan.FromSeconds(1));

        Assert.True(retryCancellation.IsCancellationRequested);
        Assert.Equal(1, calls);
        Assert.Single(notifications);
    }

    [Fact]
    public async Task Dispose_CapturedLateStatusCallback_DoesNotReuseDisposedGeneration()
    {
        var (bridge, provider, _, _) = CreateProvider(new[] { MainSession() });
        bridge.RaiseStatus(ConnectionStatus.Connected);
        var capturedStatusHandlers = bridge.CaptureStatusChangedHandlers();
        Assert.NotNull(capturedStatusHandlers);

        await provider.DisposeAsync();

        Exception? exception = null;
        try
        {
            capturedStatusHandlers!(bridge, ConnectionStatus.Disconnected);
        }
        catch (Exception ex)
        {
            exception = ex;
        }
        Assert.Null(exception);
    }

    // ─────────────────────────────────────────────────────────────────────
    //  Compose-target fix: covers the "fresh install, zero sessions" path
    //  that previously stranded optimistic state under a synthetic "main"
    //  key while the gateway echoed events back under "agent:main:main".
    //  See OpenClawChatDataProvider.BuildSnapshotLocked for the design.
    // ─────────────────────────────────────────────────────────────────────

    private static (FakeBridge bridge, OpenClawChatDataProvider provider, List<ChatDataSnapshot> snapshots)
        CreateConnectedProvider(string canonicalMainKey = "agent:main:main")
    {
        var (bridge, provider, snapshots, _) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = canonicalMainKey;
        bridge.RaiseStatus(ConnectionStatus.Connected);
        // Mirror real gateway behavior: after handshake the gateway always
        // emits sessions.list (even an empty one). The provider needs that
        // signal to flip ComposeTarget.IsReady on, so that the UI doesn't
        // briefly render the welcome zero-state for returning users whose
        // real sessions are about to be delivered.
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        return (bridge, provider, snapshots);
    }

    private static (FakeBridge bridge, OpenClawChatDataProvider provider, List<ChatDataSnapshot> snapshots, List<ChatProviderNotification> notifications)
        CreateConnectedProviderWithNotifications(string canonicalMainKey = "agent:main:main")
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider();
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = canonicalMainKey;
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions(Array.Empty<SessionInfo>());
        return (bridge, provider, snapshots, notifications);
    }

    [Fact]
    public async Task SendMessageAsync_FreshInstall_QueuedStateKeyedByCanonicalSessionKey()
    {
        // Regression for the zero-state bug: the user clicks a suggestion on
        // a fresh install (zero sessions). The queued local state must land in
        // a timeline keyed by the gateway's canonical session key — NOT a
        // literal "main". Otherwise the gateway's chat events (which come
        // back keyed by the canonical key) build a SECOND timeline and the
        // pending state is orphaned.
        var (bridge, provider, snapshots) = CreateConnectedProvider("agent:main:main");
        await provider.LoadAsync();

        await provider.SendMessageAsync("agent:main:main", "hi");

        Assert.Contains(bridge.SentMessages, m => m == "hi");
        Assert.Equal("agent:main:main", bridge.SentSessionKeys[0]);
        var latest = snapshots[^1];
        Assert.True(latest.Timelines.ContainsKey("agent:main:main"));
        Assert.False(latest.Timelines.ContainsKey("main"),
            "The provider must never key timelines by the literal 'main' alias.");
        Assert.Single(latest.Timelines["agent:main:main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.User && e.Text == "hi");
        Assert.Empty(GetQueuedMessages(latest, "agent:main:main"));
    }

    [Fact]
    public async Task SendMessageAsync_FreshInstall_SnapshotExposesComposeOnlyTimeline()
    {
        // Before the first SessionsUpdated arrives, the gateway-side session
        // doesn't exist yet, so Threads is empty. But the queued user message
        // must still be reachable to the UI: it's stored under the
        // compose-target key. The UI then synthesizes a compose-only thread
        // (matching the canonical key) so the timeline can render.
        var (_, provider, snapshots) = CreateConnectedProvider("agent:main:main");
        await provider.LoadAsync();

        await provider.SendMessageAsync("agent:main:main", "hi");

        var latest = snapshots[^1];
        // BuildSnapshotLocked surfaces a synthetic ChatThread when the
        // compose key has queued/active local state but isn't materialized yet.
        Assert.Single(latest.Threads);
        Assert.Equal("agent:main:main", latest.Threads[0].Id);
        Assert.Equal("agent:main:main", latest.ComposeTarget.SessionKey);
    }

    [Fact]
    public async Task SessionsUpdated_AfterFirstSend_PreservesQueuedLocalState()
    {
        // The critical assertion: when the gateway materializes the session
        // and emits SessionsUpdated with the canonical key, the direct local
        // state that was written under that exact key SURVIVES (no second
        // empty timeline gets created on top of it).
        var (bridge, provider, snapshots) = CreateConnectedProvider("agent:main:main");
        await provider.LoadAsync();
        await provider.SendMessageAsync("agent:main:main", "hi");

        bridge.RaiseSessions(new[]
        {
            new SessionInfo { Key = "agent:main:main", IsMain = true, DisplayName = "Main session", Status = "active" }
        });

        var latest = snapshots[^1];
        Assert.Single(latest.Threads);
        Assert.Equal("agent:main:main", latest.Threads[0].Id);
        var timeline = latest.Timelines["agent:main:main"];
        Assert.Single(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User && e.Text == "hi");
        Assert.Empty(GetQueuedMessages(latest, "agent:main:main"));
    }

    [Fact]
    public async Task ChatEvent_WithEmptySessionKey_IsDropped()
    {
        // The "main" literal fallback in event handlers was the second half
        // of the bug: it would silently route mis-routed events to a synthetic
        // bucket. The fix is to drop the event and log — surfacing protocol
        // bugs instead of papering over them.
        var (bridge, provider, snapshots, notifications) = CreateConnectedProviderWithNotifications("agent:main:main");
        await provider.LoadAsync();
        await provider.SendMessageAsync("agent:main:main", "hi");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "",
            Role = "assistant",
            Text = "echo with no session key — should be dropped"
        });

        // And specifically: no synthetic "main" timeline was created.
        var latest = snapshots[^1];
        var timeline = latest.Timelines["agent:main:main"];
        Assert.False(latest.Timelines.ContainsKey("main"));
        Assert.DoesNotContain(timeline.Entries, e => e.Text.Contains("echo with no session key"));
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Tone == ChatTone.Warning &&
            e.Text == "Chat_Notification_KeylessEventDroppedMessage");
        Assert.Single(notifications, n => n.Title == "Chat_Notification_KeylessEventDropped");
        Assert.DoesNotContain(notifications, n =>
            (n.Title?.Contains("echo with no session key") ?? false) ||
            (n.Message?.Contains("echo with no session key") ?? false));
    }

    [Fact]
    public async Task KeylessEvents_RaiseOnlyOneDiagnostic()
    {
        var (bridge, provider, snapshots, notifications) = CreateConnectedProviderWithNotifications("agent:main:main");
        await provider.LoadAsync();

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "",
            Role = "assistant",
            Text = "first dropped payload"
        });
        bridge.RaiseAgent(MakeAgentEvent("assistant", """{"delta":"second dropped payload"}""", sessionKey: ""));
        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "",
            Role = "assistant",
            Text = "third dropped payload"
        });

        Assert.Single(notifications, n => n.Title == "Chat_Notification_KeylessEventDropped");
        Assert.Single(snapshots[^1].Timelines["agent:main:main"].Entries, e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Text == "Chat_Notification_KeylessEventDroppedMessage");
        Assert.DoesNotContain(notifications, n =>
            (n.Title?.Contains("dropped payload") ?? false) ||
            (n.Message?.Contains("dropped payload") ?? false));
    }

    [Fact]
    public async Task KeylessEvents_DiagnosticResetsOnReconnect()
    {
        // The one-shot guard should be reset when the gateway reconnects so
        // that a still-broken gateway surfaces the notification again in the
        // new session instead of staying silent forever.
        var (bridge, provider, _, notifications) = CreateConnectedProviderWithNotifications("agent:main:main");
        await provider.LoadAsync();

        // First keyless event — diagnostic fires once.
        bridge.RaiseChat(new ChatMessageInfo { SessionKey = "", Role = "assistant", Text = "pre-reconnect drop" });
        Assert.Single(notifications, n => n.Title == "Chat_Notification_KeylessEventDropped");

        // Simulate gateway disconnect + reconnect.
        bridge.RaiseStatus(ConnectionStatus.Disconnected);
        bridge.HasHandshakeSnapshot = true;
        bridge.MainSessionKey = "agent:main:main";
        bridge.RaiseStatus(ConnectionStatus.Connected);
        bridge.RaiseSessions(Array.Empty<SessionInfo>());

        // After reconnect, the same keyless-event drop should fire the diagnostic again.
        bridge.RaiseChat(new ChatMessageInfo { SessionKey = "", Role = "assistant", Text = "post-reconnect drop" });
        Assert.Equal(2, notifications.Count(n => n.Title == "Chat_Notification_KeylessEventDropped"));
        Assert.DoesNotContain(notifications, n =>
            (n.Title?.Contains("pre-reconnect drop") ?? false) ||
            (n.Message?.Contains("pre-reconnect drop") ?? false) ||
            (n.Title?.Contains("post-reconnect drop") ?? false) ||
            (n.Message?.Contains("post-reconnect drop") ?? false));
    }

    [Fact]
    public async Task RunUsage_RoutesSessionlessActiveRun_AndFencesReplayForeignRunsAndNewTurns()
    {
        var (bridge, provider, snapshots, notifications) = CreateProvider([MainSession()]);
        await using var lifetime = provider;
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "run"));
        var usage = MakeAgentEvent("usage", """{"outputTokens":120}""", sessionKey: "", runId: "run");
        usage.Seq = 8;
        bridge.RaiseAgent(usage);
        Assert.Equal(120, snapshots[^1].Timelines["main"].RunUsage!.OutputTokens);
        Assert.DoesNotContain(notifications, n => n.Title == "Chat_Notification_KeylessEventDropped");

        usage.Data = JsonDocument.Parse("""{"outputTokens":999}""").RootElement.Clone();
        usage.RunId = "foreign";
        usage.Seq = 10;
        bridge.RaiseAgent(usage);
        Assert.Equal(120, snapshots[^1].Timelines["main"].RunUsage!.OutputTokens);
        usage.RunId = "run";
        usage.SessionKey = "other";
        bridge.RaiseAgent(usage);
        Assert.Null(snapshots[^1].Timelines["other"].RunUsage);
        usage.SessionKey = "main";
        usage.Seq = 7;
        bridge.RaiseAgent(usage);
        Assert.Equal(120, snapshots[^1].Timelines["main"].RunUsage!.OutputTokens);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"end"}""", runId: "run"));
        usage.Data = JsonDocument.Parse("""{"outputTokens":115}""").RootElement.Clone();
        usage.Seq = 9;
        bridge.RaiseAgent(usage);
        Assert.Equal(115, snapshots[^1].Timelines["main"].RunUsage!.OutputTokens);
        Assert.False(snapshots[^1].Timelines["main"].TurnActive);

        bridge.RaiseAgent(MakeAgentEvent("lifecycle", """{"phase":"start"}""", runId: "next-run"));
        bridge.RaiseAgent(usage);
        Assert.Null(snapshots[^1].Timelines["main"].RunUsage!.OutputTokens);
    }

    [Fact]
    public async Task AgentEvent_WithEmptySessionKey_IsDroppedAndDiagnosed()
    {
        var (bridge, provider, snapshots, notifications) = CreateConnectedProviderWithNotifications("agent:main:main");
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeAgentEvent("assistant", """{"delta":"secret agent payload"}""", sessionKey: ""));

        var latest = snapshots[^1];
        var timeline = latest.Timelines["agent:main:main"];
        Assert.False(latest.Timelines.ContainsKey("main"));
        Assert.DoesNotContain(timeline.Entries, e => e.Text.Contains("secret agent payload"));
        Assert.Contains(timeline.Entries, e =>
            e.Kind == ChatTimelineItemKind.Status &&
            e.Tone == ChatTone.Warning &&
            e.Text == "Chat_Notification_KeylessEventDroppedMessage");
        Assert.Single(notifications, n => n.Title == "Chat_Notification_KeylessEventDropped");
        Assert.DoesNotContain(notifications, n =>
            (n.Title?.Contains("secret agent payload") ?? false) ||
            (n.Message?.Contains("secret agent payload") ?? false));
    }

    [Fact]
    public async Task ChatEvent_WithCanonicalSessionKey_AppendsToExistingTimeline()
    {
        // Happy path: gateway echoes assistant text back under the same
        // canonical key the optimistic entry used. They land in one timeline.
        var (bridge, provider, snapshots) = CreateConnectedProvider("agent:main:main");
        await provider.LoadAsync();
        await provider.SendMessageAsync("agent:main:main", "hi");

        bridge.RaiseChat(new ChatMessageInfo
        {
            SessionKey = "agent:main:main",
            Role = "assistant",
            Text = "hello back",
            State = "final"
        });

        var latest = snapshots[^1];
        var timeline = latest.Timelines["agent:main:main"];
        Assert.Contains(timeline.Entries, e => e.Kind == ChatTimelineItemKind.User && e.Text == "hi");
        Assert.Contains(timeline.Entries, e => e.Kind == ChatTimelineItemKind.Assistant && e.Text == "hello back");
        Assert.False(latest.Timelines.ContainsKey("main"));
    }

    [Fact]
    public async Task SendMessageAsync_PreHandshake_GatewayClientRefusesViaProvider()
    {
        // Provider-level proof that the upstream guard fires: SendMessageAsync
        // bubbles the InvalidOperationException raised by the gateway client's
        // ResolveEffectiveSessionKey when no canonical sessionKey is known.
        // (The pure-function unit test for the helper itself lives in
        //  OpenClawGatewayClientSessionKeyTests in OpenClaw.Shared.Tests.)
        var (bridge, provider, _, _) = CreateProvider();
        bridge.IsConnected = true;
        bridge.SendBehavior = (_, key, _) =>
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException(
                    "chat.send requires a sessionKey, but the gateway handshake has not resolved one yet.");
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await provider.SendMessageAsync("", "hi"));
    }

    [Fact]
    public async Task ResolveDefaultThreadId_PrefersIsMain_NotLiteralStringMatch()
    {
        // The pre-refactor ResolveDefaultThreadIdLocked heuristic compared
        // thread.Id to the literal "main", which would silently lose the
        // default when the canonical key was "agent:main:main".
        var (bridge, provider, snapshots) = CreateConnectedProvider("agent:main:main");
        bridge.RaiseSessions(new[]
        {
            new SessionInfo { Key = "agent:main:other", IsMain = false, DisplayName = "Other" },
            new SessionInfo { Key = "agent:main:main",  IsMain = true,  DisplayName = "Main" }
        });
        var snap = await provider.LoadAsync();
        Assert.Equal("agent:main:main", snap.DefaultThreadId);
    }

    [Fact]
    public async Task RememberSelectedThread_PrefersSelectionAfterReload()
    {
        using var temp = new TempDirectory();
        var sessions = new[]
        {
            new SessionInfo { Key = "agent:main:main", IsMain = true, DisplayName = "Main" },
            new SessionInfo { Key = "agent:main:review", IsMain = false, DisplayName = "Review", Model = "gpt-5.1", Provider = "openai" }
        };
        var (_, provider, _, _) = CreateProvider(
            sessions,
            lastChatStatePath: Path.Combine(temp.DirectoryPath, "last-chat-state.json"));

        var first = await provider.LoadAsync();
        Assert.Equal("agent:main:main", first.DefaultThreadId);

        provider.RememberSelectedThread("agent:main:review");
        var reloaded = await provider.LoadAsync();

        Assert.Equal("agent:main:review", reloaded.DefaultThreadId);
        Assert.Equal("agent:main:review", provider.CachedLastChatState?.DefaultThreadId);
        Assert.Equal("Review", provider.CachedLastChatState?.ThreadTitle);
        Assert.Equal("gpt-5.1", provider.CachedLastChatState?.Model);
        Assert.Equal("openai", provider.CachedLastChatState?.ModelProvider);
    }

    [Fact]
    public async Task RememberSelectedThread_FallsBackWhenSelectionDisappears()
    {
        using var temp = new TempDirectory();
        var main = new SessionInfo { Key = "agent:main:main", IsMain = true, DisplayName = "Main" };
        var review = new SessionInfo { Key = "agent:main:review", IsMain = false, DisplayName = "Review" };
        var (bridge, provider, snapshots, _) = CreateProvider(
            new[] { main, review },
            lastChatStatePath: Path.Combine(temp.DirectoryPath, "last-chat-state.json"));

        await provider.LoadAsync();
        provider.RememberSelectedThread("agent:main:review");
        snapshots.Clear();

        bridge.RaiseSessions(new[] { main });

        Assert.Equal("agent:main:main", snapshots[^1].DefaultThreadId);
        Assert.Equal("agent:main:main", provider.CachedLastChatState?.DefaultThreadId);
    }

    [Fact]
    public async Task RememberSelectedThread_CancelsPendingDefaultStateSave()
    {
        using var temp = new TempDirectory();
        var statePath = Path.Combine(temp.DirectoryPath, "last-chat-state.json");
        var main = new SessionInfo { Key = "agent:main:main", IsMain = true, DisplayName = "Main" };
        var review = new SessionInfo { Key = "agent:main:review", IsMain = false, DisplayName = "Review" };
        var (bridge, provider, _, _) = CreateProvider(
            new[] { main, review },
            lastChatStatePath: statePath,
            lastChatStateSaveDelay: TimeSpan.FromMilliseconds(25));

        bridge.RaiseSessions(new[] { main, review });
        provider.RememberSelectedThread("agent:main:review");

        await Task.Delay(150);

        var persisted = OpenClawChatDataProvider.LoadLastChatState(statePath);
        Assert.Equal("agent:main:review", persisted?.DefaultThreadId);
    }

    [Fact]
    public async Task RememberSelectedThread_ModelsBeforeSessionsKeepsSavedSelectionPending()
    {
        using var temp = new TempDirectory();
        var statePath = Path.Combine(temp.DirectoryPath, "last-chat-state.json");
        await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new OpenClawChatDataProvider.LastChatState
        {
            DefaultThreadId = "agent:main:review",
            ThreadTitle = "Review (main/review)",
            Model = "gpt-5.1",
            ModelProvider = "openai",
            AvailableModels = new[] { "gpt-5.0" }
        }));
        var main = new SessionInfo { Key = "agent:main:main", IsMain = true, DisplayName = "Main" };
        var review = new SessionInfo { Key = "agent:main:review", IsMain = false, DisplayName = "Review", Model = "gpt-5.1", Provider = "openai" };
        var (bridge, provider, snapshots, _) = CreateProvider(
            lastChatStatePath: statePath,
            lastChatStateSaveDelay: TimeSpan.FromMilliseconds(25));

        await provider.LoadAsync();
        snapshots.Clear();

        bridge.RaiseModels(new ModelsListInfo
        {
            Models = new List<ModelInfo>
            {
                new() { Id = "gpt-5.1", Name = "GPT-5.1" }
            }
        });

        Assert.Equal("agent:main:review", snapshots[^1].DefaultThreadId);
        Assert.Equal("agent:main:review", provider.CachedLastChatState?.DefaultThreadId);

        await Task.Delay(150);
        var persistedBeforeSessions = OpenClawChatDataProvider.LoadLastChatState(statePath);
        Assert.Equal("agent:main:review", persistedBeforeSessions?.DefaultThreadId);

        bridge.RaiseSessions(new[] { main, review });

        Assert.Equal("agent:main:review", snapshots[^1].DefaultThreadId);
        Assert.Equal("agent:main:review", provider.CachedLastChatState?.DefaultThreadId);
    }

    // ─── RespondToPermissionAsync routes through the RPC bridge ────────────
    // These tests pin the slash-command → RPC behavioral pivot. The old code
    // sent ``/approve <id> <decision>`` as chat input, which deadlocked
    // because the agent was blocked on the approval. The new code calls
    // bridge.ResolveExecApprovalAsync. If a refactor reintroduces a slash
    // command path here, these tests fail.
    // ──────────────────────────────────────────────────────────────────────

    private static AgentEventInfo MakeApprovalRequestedEvent(string approvalId, string sessionKey = "main")
        => MakeApprovalRequestedEventWithIds(approvalId, approvalId, sessionKey);

    private static AgentEventInfo MakeApprovalRequestedEventWithIds(
        string approvalId,
        string? approvalSlug,
        string sessionKey = "main",
        string title = "Exec approval")
    {
        var json = $$"""
            {
              "phase": "requested",
              "approvalId": "{{approvalId}}",
              "approvalSlug": "{{approvalSlug ?? ""}}",
              "host": "gateway",
              "command": "openclaw nodes invoke --node \"Windows Node\" --command system.run",
              "title": "{{title}}",
              "message": "Approve this exec?",
              "agentId": "main"
            }
            """;
        return MakeAgentEvent("approval", json, sessionKey: sessionKey);
    }

    [Fact]
    public async Task ApprovalRequestedForDirectChildPublishesItsOwnPendingTimeline()
    {
        const string childKey = "agent:main:subagent:approval";
        var child = new SessionInfo
        {
            Key = childKey,
            AgentId = "worker",
            ParentSessionKey = "main",
            Classification = "subagent",
            Status = "done",
            SubagentRunState = "paused",
        };
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession(), child]);
        await using var lifetime = provider;
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-child-1", childKey));

        Assert.NotNull(snapshots[^1].Timelines[childKey].PendingPermission);
    }

    [Fact]
    public async Task RespondToPermissionAsync_AllowRoutesAllowOnceThroughRpcAndClearsBanner()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-allow-1"));
        // Banner must be visible before the response.
        Assert.NotNull(snapshots[^1].Timelines["main"].PendingPermission);

        await provider.RespondToPermissionAsync("main", "appr-allow-1", allow: true);

        // RPC was called with allow-once (NOT a slash command).
        Assert.Single(bridge.ResolvedApprovals);
        Assert.Equal("appr-allow-1", bridge.ResolvedApprovals[0].Id);
        Assert.Equal("allow-once", bridge.ResolvedApprovals[0].Decision);

        // No chat message was sent (would mean a slash-command regression).
        Assert.Empty(bridge.SentMessages);

        // Banner cleared on success.
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task RespondToPermissionAsync_DenyRoutesDenyThroughRpcAndClearsBanner()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-deny-1"));
        Assert.NotNull(snapshots[^1].Timelines["main"].PendingPermission);

        await provider.RespondToPermissionAsync("main", "appr-deny-1", allow: false);

        Assert.Single(bridge.ResolvedApprovals);
        Assert.Equal("appr-deny-1", bridge.ResolvedApprovals[0].Id);
        Assert.Equal("deny", bridge.ResolvedApprovals[0].Decision);
        Assert.Empty(bridge.SentMessages);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task RespondToPermissionAsync_AllowAlwaysRoutesAllowAlwaysThroughRpcAndMarksAlwaysAllowed()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-always-1"));
        var pendingEntry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Contains(ChatPermissionActionKeys.AllowAlways, pendingEntry.PermissionActions!);

        await provider.RespondToPermissionAsync("main", "appr-always-1", ChatPermissionActionKeys.AllowAlways);

        Assert.Single(bridge.ResolvedApprovals);
        Assert.Equal("appr-always-1", bridge.ResolvedApprovals[0].Id);
        Assert.Equal("allow-always", bridge.ResolvedApprovals[0].Decision);
        Assert.Empty(bridge.SentMessages);

        var decidedEntry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.AllowedAlways, decidedEntry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task RespondToPermissionAsync_UnreviewableCommandBlocksDirectAllowButPermitsDeny()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeAgentEvent("approval", JsonSerializer.Serialize(new
        {
            phase = "requested",
            approvalId = "appr-unsafe-1",
            command = new string('x', 20 * 1024),
        })));

        var pending = snapshots[^1].Timelines["main"].PendingPermission;
        Assert.NotNull(pending);
        Assert.Equal([ChatPermissionActionKeys.Deny], pending.Actions);

        await provider.RespondToPermissionAsync("main", "appr-unsafe-1", allow: true);
        await provider.RespondToPermissionAsync("main", "appr-unsafe-1", ChatPermissionActionKeys.AllowAlways);

        Assert.Empty(bridge.ResolvedApprovals);
        Assert.Equal("appr-unsafe-1", snapshots[^1].Timelines["main"].PendingPermission?.RequestId);

        await provider.RespondToPermissionAsync("main", "appr-unsafe-1", allow: false);

        Assert.Single(bridge.ResolvedApprovals);
        Assert.Equal(ChatPermissionActionKeys.Deny, bridge.ResolvedApprovals[0].Decision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task RespondToPermissionAsync_RpcThrows_BannerPreservedForRetry()
    {
        // Critical contract: if ResolveExecApprovalAsync throws (e.g. gateway
        // disconnected, see OpenClawGatewayClient.ResolveExecApprovalAsync's
        // explicit IsConnected guard), the banner MUST remain so the user can
        // retry. Clearing it would silently swallow the failure and leave
        // the agent waiting on an approval the user has no way to re-issue.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-fail-1"));
        var before = snapshots[^1].Timelines["main"].PendingPermission;
        Assert.NotNull(before);

        bridge.ResolveApprovalBehavior = (_, _) =>
            Task.FromException(new InvalidOperationException("gateway not connected"));

        await provider.RespondToPermissionAsync("main", "appr-fail-1", allow: true);

        Assert.Single(bridge.ResolvedApprovals);
        // Banner preserved on failure — the matching pending request is still there.
        var after = snapshots[^1].Timelines["main"].PendingPermission;
        Assert.NotNull(after);
        Assert.Equal("appr-fail-1", after!.RequestId);
    }

    [Fact]
    public async Task ResolvedEcho_WithAllowDecision_MarksEntryAllowedNotExpired()
    {
        // Regression for the "approvals always render Expired" race: the
        // gateway broadcasts exec.approval.resolved on the same WebSocket the
        // RPC response travels on, and the echo typically wins the race. The
        // terminal-phase handler must honor the gateway's actual decision
        // (phase="resolved" → Allowed) rather than the legacy default Expired,
        // otherwise ResolvePermission's no-overwrite guard then blocks the
        // user-click stamp from ever landing.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-echo-allow"));
        bridge.RaiseAgent(MakeApprovalResolvedEvent("appr-echo-allow", phase: "resolved"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.Allowed, entry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task ResolvedEcho_WithAllowAlwaysDecision_MarksEntryAlwaysAllowed()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-echo-always"));
        bridge.RaiseAgent(MakeApprovalResolvedEvent("appr-echo-always", phase: "resolved", decision: "allow-always"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.AllowedAlways, entry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task ResolvedEcho_WithDenyDecision_MarksEntryDeniedNotExpired()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-echo-deny"));
        bridge.RaiseAgent(MakeApprovalResolvedEvent("appr-echo-deny", phase: "denied"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.Denied, entry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task ResolvedEcho_WithNonDecidedTerminalPhase_StaysExpired()
    {
        // Phases that aren't allow/deny (aborted, canceled, expired, timeout,
        // error) collapse to Expired — the "decided elsewhere or never
        // decided" badge. Spot-check one of them.
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-echo-expired"));
        bridge.RaiseAgent(MakeApprovalResolvedEvent("appr-echo-expired", phase: "expired"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.Expired, entry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task ResolvedEcho_WithExpiredPhaseAndAllowDecision_StaysExpired()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-echo-expired-allow"));
        bridge.RaiseAgent(MakeApprovalResolvedEvent(
            "appr-echo-expired-allow",
            phase: "expired",
            decision: ChatPermissionActionKeys.AllowAlways));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.Expired, entry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task ApprovalRequested_DedupesUuidFirstSlugTwin_AndSlugOnlyResolvedClearsBanner()
    {
        // Regression for the second "one Expired, one Allowed" root cause:
        // the top-level translator can emit a UUID-only requested event before
        // the agent-stream slug+UUID twin. Suppressing that twin must still
        // record slug<->UUID linkage so a later slug-only terminal echo clears
        // the original UUID-keyed banner.
        const string uuid = "8653b04d-fa8f-4188-9f22-c1c4f08fe6b8";
        const string slug = "8653b04d";
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEventWithIds(uuid, approvalSlug: ""));
        bridge.RaiseAgent(MakeApprovalRequestedEventWithIds(uuid, approvalSlug: slug, title: "Command approval requested"));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(uuid, entry.PermissionRequestId);
        Assert.Equal(uuid, snapshots[^1].Timelines["main"].PendingPermission?.RequestId);

        bridge.RaiseAgent(MakeApprovalResolvedEvent(approvalId: "", phase: "resolved", approvalSlug: slug));

        entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.Allowed, entry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task ApprovalRequested_DedupesSlugFirstUuidTwin_AndUuidOnlyResolvedClearsBanner()
    {
        // Covers the reverse ordering: if the slug+UUID stream wins first,
        // the UUID-only top-level twin must not render a duplicate, and a
        // UUID-only terminal echo must still resolve the slug-keyed banner.
        const string uuid = "b4fd7109-4b8f-4706-8d47-ec7963e65d8d";
        const string slug = "b4fd7109";
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();

        bridge.RaiseAgent(MakeApprovalRequestedEventWithIds(uuid, approvalSlug: slug, title: "Command approval requested"));
        bridge.RaiseAgent(MakeApprovalRequestedEventWithIds(uuid, approvalSlug: ""));

        var entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(slug, entry.PermissionRequestId);
        Assert.Equal(slug, snapshots[^1].Timelines["main"].PendingPermission?.RequestId);

        bridge.RaiseAgent(MakeApprovalResolvedEvent(approvalId: uuid, phase: "resolved", approvalSlug: ""));

        entry = Assert.Single(snapshots[^1].Timelines["main"].Entries,
            e => e.Kind == ChatTimelineItemKind.PermissionRequest);
        Assert.Equal(ChatPermissionDecision.Allowed, entry.PermissionDecision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, int attempts = 50)
    {
        for (var i = 0; i < attempts && !condition(); i++)
            await Task.Delay(10);
    }

    private static AgentEventInfo MakeApprovalResolvedEvent(
        string approvalId,
        string phase,
        string sessionKey = "main",
        string? approvalSlug = null,
        string? decision = null)
    {
        // Mirrors the flat envelope that OpenClawGatewayClient.HandleExecApprovalEvent
        // synthesizes from a top-level exec.approval.resolved broadcast.
        var json = $$"""
            {
              "phase": "{{phase}}",
              "approvalId": "{{approvalId}}",
              "approvalSlug": "{{approvalSlug ?? approvalId}}",
              "decision": "{{decision ?? ""}}",
              "host": "gateway",
              "command": "openclaw nodes invoke --node \"Windows Node\" --command system.run",
              "agentId": "main"
            }
            """;
        return MakeAgentEvent("approval", json, sessionKey: sessionKey);
    }

    [Fact]
    public async Task RuntimeGolden_PublicSnapshotPreservesCrossDomainState()
    {
        var session = new SessionInfo
        {
            Key = "main",
            IsMain = true,
            DisplayName = "Main session",
            Status = "active",
            Model = "provider/model-a",
            Provider = "provider",
            ThinkingLevel = "high",
        };
        var (bridge, provider, snapshots, _) = CreateProvider([session]);
        bridge.MainSessionKey = "main";
        bridge.HasHandshakeSnapshot = true;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessions([session]);
            bridge.RaiseModels(new ModelsListInfo
            {
                Models =
                [
                    new ModelInfo { Id = "provider/model-a", Name = "Model A", Provider = "provider" },
                    new ModelInfo { Id = "provider/model-b", Name = "Model B", Provider = "provider" },
                ],
            });

            await provider.SendMessageAsync("main", "hello");
            bridge.RaiseAgent(MakeAgentEvent(
                "lifecycle",
                """{"phase":"start"}""",
                runId: "run-1"));
            bridge.RaiseAgent(MakeAgentEvent(
                "item",
                """{"kind":"tool","phase":"start","title":"read notes.txt","itemId":"tool-1"}""",
                runId: "run-1"));
            bridge.RaiseAgent(MakeAgentEvent(
                "approval",
                """{"phase":"requested","approvalSlug":"approve-1","approvalId":"approval-1","title":"Run command","host":"node","command":"echo ok"}""",
                runId: "run-1"));
            bridge.RaiseChat(new ChatMessageInfo
            {
                SessionKey = "main",
                Role = "assistant",
                Text = "done",
                State = "final",
                OpenClawId = "message-1",
                OpenClawSeq = 4,
            });

            var snapshot = snapshots[^1];
            Assert.Equal(
                [
                    "main|Main session||provider/model-a|high|Running|Working",
                ],
                snapshot.Threads.Select(thread =>
                    $"{thread.Id}|{thread.Title}|{thread.AgentId}|{thread.Model}|{thread.ThinkingLevel}|{thread.Status}|{thread.Activity}"));
            Assert.Equal(
                [
                    "e1|User|hello|False|||Pending",
                    "e2|ToolCall|read notes.txt|False|Tool|Interrupted|Pending",
                    "e3|PermissionRequest|echo ok|False|node||Pending",
                    "e4|Assistant|done|False|||Pending",
                ],
                snapshot.Timelines["main"].Entries.Select(entry =>
                    $"{entry.Id}|{entry.Kind}|{entry.Text}|{entry.IsStreaming}|{entry.ToolName}|{entry.ToolResult}|{entry.PermissionDecision}"));
            Assert.Equal("approve-1", snapshot.Timelines["main"].PendingPermission?.RequestId);
            Assert.Equal(["provider/model-a", "provider/model-b"], snapshot.AvailableModels);
            Assert.Equal("main", snapshot.DefaultThreadId);
            Assert.Equal(new ChatComposeTarget("main", true, "main"), snapshot.ComposeTarget);
            Assert.Equal("Connected", snapshot.ConnectionStatus);
            Assert.Equal(0, snapshot.TimelineGenerations!.GetValueOrDefault("main"));
            Assert.Empty(GetQueuedMessages(snapshot, "main"));
        }
    }

    [Fact]
    public async Task RespondToPermissionAsync_SupersededRequestBlocksStaleAllow()
    {
        var (bridge, provider, snapshots, _) = CreateProvider(new[] { MainSession() });
        await provider.LoadAsync();
        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-stale-1"));
        bridge.RaiseAgent(MakeApprovalRequestedEvent("appr-current-2"));

        await provider.RespondToPermissionAsync("main", "appr-stale-1", allow: true);

        Assert.Empty(bridge.ResolvedApprovals);
        Assert.Equal("appr-current-2", snapshots[^1].Timelines["main"].PendingPermission?.RequestId);

        await provider.RespondToPermissionAsync("main", "appr-current-2", allow: true);

        var resolved = Assert.Single(bridge.ResolvedApprovals);
        Assert.Equal("appr-current-2", resolved.Id);
        Assert.Equal(ChatPermissionActionKeys.AllowOnce, resolved.Decision);
        Assert.Null(snapshots[^1].Timelines["main"].PendingPermission);
    }

    [Fact]
    public async Task RespondToPermissionAsync_StaleAllowStopsBeforeProductionWebSocketIo()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateBrowse(), token);
        using var identity = new OpenClaw.TestSupport.TempDirectory();
        using var client = new OpenClawGatewayClient(
            server.Endpoint.AbsoluteUri,
            token,
            NullLogger.Instance,
            identityPath: identity.Path,
            ignoreStoredDeviceToken: true,
            persistHandshakeDeviceTokens: false);
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandshakeSucceeded += (_, _) => handshake.TrySetResult();
        await client.ConnectAsync();
        await handshake.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var bridge = new GatewayClientChatBridge(client);
        var snapshots = new List<ChatDataSnapshot>();
        await using var provider = new OpenClawChatDataProvider(bridge);
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);
        await provider.LoadAsync();
        string? PendingPermissionId() =>
            snapshots.LastOrDefault() is { } snapshot
            && snapshot.Timelines.TryGetValue(GatewayScenario.MainSessionKey, out var timeline)
                ? timeline.PendingPermission?.RequestId
                : null;

        await server.PublishAgentEventAsync(GatewayScenario.MainSessionKey, new
        {
            phase = "requested",
            approvalId = "fixture-stale-provider",
            command = "echo stale",
        });
        await WaitForConditionAsync(() => PendingPermissionId() == "fixture-stale-provider");
        await server.PublishAgentEventAsync(GatewayScenario.MainSessionKey, new
        {
            phase = "requested",
            approvalId = "fixture-current-provider",
            command = "echo current",
        });
        await WaitForConditionAsync(() => PendingPermissionId() == "fixture-current-provider");

        await provider.RespondToPermissionAsync(
            GatewayScenario.MainSessionKey,
            "fixture-stale-provider",
            allow: true);
        await Task.Delay(100);

        Assert.DoesNotContain(
            server.Requests,
            request => request.Method == "exec.approval.resolve"
                && request.ApprovalId == "fixture-stale-provider");
        Assert.Equal(
            "fixture-current-provider",
            PendingPermissionId());

        await provider.RespondToPermissionAsync(
            GatewayScenario.MainSessionKey,
            "fixture-current-provider",
            allow: true);
        var resolved = await server.WaitForCompletedRequestAsync("exec.approval.resolve");

        Assert.Equal("fixture-current-provider", resolved.ApprovalId);
        Assert.Equal("allow-once", resolved.Decision);
        Assert.Equal("ok", resolved.Outcome);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task RuntimeGolden_ResetAtomicallyClearsQueueAndAdvancesGeneration()
    {
        var (bridge, provider, snapshots, _) = CreateProvider([MainSession()]);
        bridge.MainSessionKey = "main";
        bridge.HasHandshakeSnapshot = true;
        bridge.SendResults.Enqueue(new ChatSendResult { RunId = "run-1", Status = "started" });

        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            bridge.RaiseSessions([MainSession()]);
            await provider.SendMessageAsync("main", "first");
            bridge.RaiseAgent(MakeAgentEvent(
                "lifecycle",
                """{"phase":"start"}""",
                runId: "run-1"));
            await provider.SendMessageAsync("main", "second");

            var queuedSnapshot = snapshots[^1];
            Assert.Equal(
                ["q2|second|Queued"],
                GetQueuedMessages(queuedSnapshot, "main")
                    .Select(message => $"{message.Id}|{message.Text}|{message.SendState}"));

            var result = await provider.ExecuteLifecycleCommandAsync(
                "main",
                ChatLifecycleCommandKind.Reset);

            Assert.True(result.Succeeded);
            var resetSnapshot = snapshots[^1];
            Assert.Empty(resetSnapshot.Timelines["main"].Entries);
            Assert.True(resetSnapshot.Timelines["main"].HistoryLoaded);
            Assert.Empty(GetQueuedMessages(resetSnapshot, "main"));
            Assert.Equal(1, resetSnapshot.TimelineGenerations!["main"]);
            await WaitForConditionAsync(() => bridge.AbortedRunIds.Count == 2);
            Assert.Contains("run-1", bridge.AbortedRunIds);
            Assert.Equal(2, bridge.AbortedRunIds.Distinct(StringComparer.Ordinal).Count());
        }
    }

    [Fact]
    public async Task LoadHistoryAsync_QueuedDeliveryCannotSupersedeLatestResetGenerationDrain()
    {
        using var temp = new TempDirectory();
        var bridge = new FakeBridge
        {
            Sessions = [MainSession()],
            HistoryBehavior = key => Task.FromResult(new ChatHistoryInfo
            {
                SessionKey = key ?? string.Empty,
                Messages =
                [
                    new ChatMessageInfo
                    {
                        Role = "assistant",
                        Text = "stale history",
                        OpenClawSeq = 1,
                    },
                ],
            }),
        };
        var deliveries = new List<Action>();
        var snapshots = new List<ChatDataSnapshot>();
        var provider = new OpenClawChatDataProvider(
            bridge,
            post: deliveries.Add,
            toolMetaCacheFilePath: Path.Combine(
                temp.DirectoryPath,
                "tool-metadata.json"));
        provider.Changed += (_, args) => snapshots.Add(args.Snapshot);
        await using (provider)
        {
            await provider.LoadAsync();
            await provider.LoadHistoryAsync("main");
            Assert.Single(deliveries);

            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            Assert.Equal(2, deliveries.Count);

            deliveries[0]();
            deliveries[1]();

            var snapshot = Assert.Single(snapshots);
            Assert.Empty(snapshot.Timelines["main"].Entries);
            Assert.Equal(1, snapshot.TimelineGenerations!["main"]);
        }
    }

    [Fact]
    public async Task LoadHistoryAsync_DelayedRetryDoesNotCrossResetGeneration()
    {
        var retries = new List<Func<Task>>();
        var calls = 0;
        var (bridge, provider, _, _) = CreateProvider(
            [MainSession()],
            historyRetryScheduler: (_, _, retry) =>
            {
                retries.Add(retry);
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
        {
            calls++;
            throw new InvalidOperationException("history unavailable");
        };
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main");
            var retry = Assert.Single(retries);
            Assert.Equal(1, GetHistoryRetryEntryCount(provider));

            bridge.RaiseSessionCommandCompleted(new SessionCommandResult
            {
                Method = "sessions.reset",
                Ok = true,
                Key = "main",
            });
            Assert.Equal(0, GetHistoryRetryEntryCount(provider));
            await retry();

            Assert.Equal(1, calls);
            Assert.Single(retries);
        }
    }

    [Fact]
    public async Task HistoryResetCleanup_PreservesCurrentGenerationPendingWork()
    {
        var (_, provider, _, _) = CreateProvider([MainSession()]);
        await using (provider)
        {
            await provider.LoadAsync();
            var state = GetConversationState(provider);
            var loader = GetHistoryLoader(provider);
            var oldToken = state.CaptureHistoryToken("main");
            var reset = state.ResetThread(
                "main",
                new ChatProjectionContext(
                    "main",
                    HasHandshakeSnapshot: true));
            var currentToken = state.CaptureHistoryToken("main");
            var pending = GetHistoryPendingReloads(loader);
            var retries = GetHistoryRetryEntries(loader);
            pending["main"] = currentToken;
            retries[oldToken] = 1;
            retries[currentToken] = 1;

            loader.ApplyReset("main", reset.ResetGeneration);

            Assert.Equal(currentToken, pending["main"]);
            Assert.False(retries.ContainsKey(oldToken));
            Assert.Equal(1, retries[currentToken]);
        }
    }

    [Fact]
    public async Task HistoryRetry_StaleTokenCannotOccupyCurrentPendingSlot()
    {
        var retries = new List<Func<Task>>();
        var (bridge, provider, _, _) = CreateProvider(
            [MainSession()],
            historyRetryScheduler: (_, _, retry) =>
            {
                retries.Add(retry);
                return Task.CompletedTask;
            });
        bridge.HistoryBehavior = _ =>
            throw new InvalidOperationException("history unavailable");
        await using (provider)
        {
            await provider.LoadAsync();
            bridge.RaiseStatus(ConnectionStatus.Connected);
            await provider.LoadHistoryAsync("main", force: true);
            var staleRetry = Assert.Single(retries);
            var currentHistory = new TaskCompletionSource<ChatHistoryInfo>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var loader = GetHistoryLoader(provider);
            bridge.HistoryBehavior = _ => currentHistory.Task;

            var state = GetConversationState(provider);
            var reset = state.ResetThread(
                "main",
                new ChatProjectionContext(
                    "main",
                    HasHandshakeSnapshot: true));
            loader.ApplyReset("main", reset.ResetGeneration);
            var currentLoad = provider.LoadHistoryAsync(
                "main",
                force: true,
                authoritative: true);
            await Task.Yield();

            await staleRetry();

            Assert.Empty(GetHistoryPendingReloads(loader));
            currentHistory.SetResult(new ChatHistoryInfo
            {
                SessionKey = "main",
            });
            await currentLoad;
        }
    }

    [Fact]
    public void LoadLastChatState_WithCorruptedJson_ReturnsNull()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.DirectoryPath, "last-chat-state.json");
        File.WriteAllText(path, "{not json");

        var state = OpenClawChatDataProvider.LoadLastChatState(path);

        Assert.Null(state);
    }

    private static IReadOnlyList<ChatQueuedMessage> GetQueuedMessages(ChatDataSnapshot snapshot, string threadId)
        => snapshot.QueuedMessagesByThread is not null &&
           snapshot.QueuedMessagesByThread.TryGetValue(threadId, out var queued)
            ? queued
            : Array.Empty<ChatQueuedMessage>();

    private static Action AssertSingleQueuedAction(ConcurrentQueue<Action> queued)
    {
        Assert.True(queued.TryDequeue(out var action));
        Assert.Empty(queued);
        return action;
    }

    private static ISet<string> GetQueuedDrainScheduledThreads(OpenClawChatDataProvider provider)
    {
        var stateField = typeof(OpenClawChatDataProvider).GetField(
            "_state",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var state = Assert.IsType<ChatConversationState>(stateField?.GetValue(provider));
        var queueField = typeof(ChatConversationState).GetField(
            "_queue",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var queue = Assert.IsType<ChatQueueState>(queueField?.GetValue(state));
        var scheduledField = typeof(ChatQueueState).GetField(
            "_drainScheduledThreads",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(scheduledField);
        return Assert.IsAssignableFrom<ISet<string>>(scheduledField.GetValue(queue));
    }

    private static void MarkPersistedMessageAborted(
        OpenClawChatDataProvider provider,
        string threadId,
        string messageId)
    {
        var field = typeof(OpenClawChatDataProvider).GetField(
            "_persistence",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        var persistence =
            Assert.IsType<ChatStatePersistence>(field.GetValue(provider));
        Assert.True(persistence.TryAddAbortedIds(
            threadId,
            resetGeneration: 0,
            [messageId]));
    }

    private static int GetHistoryRetryEntryCount(OpenClawChatDataProvider provider)
    {
        var loaderField = typeof(OpenClawChatDataProvider).GetField(
            "_historyLoader",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        var loader = Assert.IsType<ChatHistoryLoader>(
            loaderField?.GetValue(provider));
        var retriesField = typeof(ChatHistoryLoader).GetField(
            "_retryCounts",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        var retries = Assert.IsAssignableFrom<System.Collections.IDictionary>(
            retriesField?.GetValue(loader));
        return retries.Count;
    }

    private static ChatConversationState GetConversationState(
        OpenClawChatDataProvider provider)
    {
        var field = typeof(OpenClawChatDataProvider).GetField(
            "_state",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        return Assert.IsType<ChatConversationState>(
            field?.GetValue(provider));
    }

    private static ChatHistoryLoader GetHistoryLoader(
        OpenClawChatDataProvider provider)
    {
        var field = typeof(OpenClawChatDataProvider).GetField(
            "_historyLoader",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        return Assert.IsType<ChatHistoryLoader>(
            field?.GetValue(provider));
    }

    private static Dictionary<string, ChatHistoryCommitToken>
        GetHistoryPendingReloads(ChatHistoryLoader loader)
    {
        var field = typeof(ChatHistoryLoader).GetField(
            "_authoritativePending",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        return Assert.IsType<
            Dictionary<string, ChatHistoryCommitToken>>(
            field?.GetValue(loader));
    }

    private static Dictionary<ChatHistoryCommitToken, int>
        GetHistoryRetryEntries(ChatHistoryLoader loader)
    {
        var field = typeof(ChatHistoryLoader).GetField(
            "_retryCounts",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        return Assert.IsType<
            Dictionary<ChatHistoryCommitToken, int>>(
            field?.GetValue(loader));
    }

    private static bool HasFailedQueuedMessage(ChatDataSnapshot snapshot, string threadId, string text) =>
        GetQueuedMessages(snapshot, threadId).Any(message =>
            message.Text == text &&
            message.SendState == ChatQueuedMessageSendState.Failed);

    private static void AssertNoQueuedTranscriptDuplicate(
        IEnumerable<ChatDataSnapshot> snapshots,
        string threadId,
        string text)
    {
        foreach (var snapshot in snapshots)
        {
            var hasQueued = GetQueuedMessages(snapshot, threadId).Any(message => message.Text == text);
            var hasTranscript = snapshot.Timelines.TryGetValue(threadId, out var timeline)
                && timeline.Entries.Any(entry => entry.Kind == ChatTimelineItemKind.User && entry.Text == text);
            Assert.False(hasQueued && hasTranscript, $"'{text}' was visible in both queue and transcript.");
        }
    }

    private sealed class TestLogger : OpenClaw.Shared.IOpenClawLogger
    {
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "openclaw-chat-attachments-" + Guid.NewGuid().ToString("N"));

        public TempDirectory()
        {
            Directory.CreateDirectory(DirectoryPath);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(DirectoryPath))
                    Directory.Delete(DirectoryPath, recursive: true);
            }
            // slopwatch-ignore: SW003 Test cleanup or fixture teardown is best-effort and must not hide the test outcome.
            catch
            {
                // Test cleanup is best-effort.
            }
        }
    }
}
