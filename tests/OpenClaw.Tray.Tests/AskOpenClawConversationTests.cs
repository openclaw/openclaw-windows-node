using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class AskOpenClawConversationTests
{
    private const string TextStep = """{"reply":"Name?","step":{"id":"name","type":"text"}}""";
    private const string OutcomeUnknownLabel = "Delivery status unknown";
    private const string NotSentLabel = "Not sent";
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Activate_LoadsHistoryThenWelcomeBeforeEnablingInput()
    {
        var f = new Fixture();
        f.Wire.History.Enqueue(Turns(("user", "hi"), ("assistant", "hello")));
        f.Wire.Chat.Enqueue(Reply("""{"reply":"Welcome back"}"""));

        await f.Conversation.ActivateAsync();

        Assert.Equal(["history", "welcome"], f.Wire.Kinds());
        Assert.Equal("""{"sessionId":"s1"}""", f.Wire.Sent[1].Params.ToJsonString());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawPhase.Ready, snapshot.Phase);
        Assert.True(snapshot.InputEnabled);
        Assert.Equal(["hi", "hello", "Welcome back"], snapshot.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public async Task UnknownOutcome_NeverResendsAndRejoinsBeforeHistoryAndInput()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        var history = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Wire.History.Enqueue(_ =>
        {
            rejoined.TrySetResult();
            return history.Task;
        });

        var send = f.Conversation.SendMessageAsync("Fix WhatsApp");
        Assert.Same(rejoined.Task, await Task.WhenAny(rejoined.Task, send));

        var pending = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, pending.Notice);
        Assert.False(pending.InputEnabled);
        history.SetResult(Json("""{"turns":[{"role":"user","text":"Fix WhatsApp"}]}"""));
        Assert.False(await send);

        Assert.Equal(["history", "welcome", "message", "welcome", "history"], f.Wire.Kinds());
        Assert.Single(f.Wire.Sent, sent => sent.Params.ContainsKey("message"));
        var snapshot = f.Conversation.Snapshot();
        Assert.True(snapshot.InputEnabled);
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, snapshot.Notice);
        Assert.Contains(snapshot.Entries, entry =>
            entry.Kind == AskOpenClawEntryKind.User && entry.Text == "Fix WhatsApp" && entry.IsHistory);
        Assert.Contains(snapshot.Entries, entry =>
            entry.Kind == AskOpenClawEntryKind.User && entry.Text == "Fix WhatsApp" &&
            !entry.IsHistory && entry.OutcomeUnknown);
        Assert.Equal(2, snapshot.Entries.Count(entry =>
            entry.Kind == AskOpenClawEntryKind.User && entry.Text == "Fix WhatsApp"));
        Assert.Equal("Welcome", snapshot.Entries[^1].Text);
    }

    [Fact]
    public async Task UnknownOutcome_RejoinFailureKeepsTheUnknownNoticeAndRetriesWithoutResending()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        f.Wire.Chat.Enqueue(Throw(GatewayRequestErrors.Create("rejoin failed", "INTERNAL_ERROR", null)));

        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        var failed = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, failed.Notice);
        Assert.Equal(AskOpenClawFailureOperation.RejoinConversation, failed.FailureOperation);
        Assert.True(failed.CanRetry);
        Assert.False(failed.InputEnabled);

        await f.Conversation.RetryAsync();

        var recovered = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, recovered.Notice);
        Assert.Equal(AskOpenClawFailureOperation.None, recovered.FailureOperation);
        Assert.True(recovered.InputEnabled);
        Assert.Equal(1, f.Wire.Sent.Count(sent => sent.Params.ContainsKey("message")));
    }

    [Fact]
    public async Task HistoryLoadFailure_IdentifiesTheOperationAndOffersRetry()
    {
        var f = new Fixture();
        f.Wire.History.Enqueue(Throw(GatewayRequestErrors.Create("history failed", "INTERNAL_ERROR", null)));

        await f.Conversation.ActivateAsync();

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.Failed, snapshot.Notice);
        Assert.Equal(AskOpenClawFailureOperation.LoadHistory, snapshot.FailureOperation);
        Assert.True(snapshot.CanRetry);
        Assert.Equal(["history"], f.Wire.Kinds());
    }

    [Fact]
    public async Task FailedActionWithFailedRejoin_IdentifiesRejoinAndDoesNotReplayAction()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(GatewayRequestErrors.Create("action rejected", "INVALID_REQUEST", null)));
        f.Wire.Chat.Enqueue(Throw(GatewayRequestErrors.Create("rejoin failed", "INTERNAL_ERROR", null)));

        Assert.False(await f.Conversation.SendMessageAsync("old answer"));

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.Failed, snapshot.Notice);
        Assert.Equal(AskOpenClawFailureOperation.RejoinConversation, snapshot.FailureOperation);
        Assert.True(snapshot.CanRetry);
        Assert.Equal(1, f.Wire.Sent.Count(sent => sent.Params.ContainsKey("message")));
        // INVALID_REQUEST refuses before the turn runs, so the text returns to the composer.
        Assert.Equal("old answer", snapshot.Draft);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Text == "old answer");

        await f.Conversation.RetryAsync();

        var recovered = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.None, recovered.Notice);
        Assert.True(recovered.InputEnabled);
        Assert.Equal(1, f.Wire.Sent.Count(sent => sent.Params.ContainsKey("message")));
    }

    [Fact]
    public async Task UnknownOutcome_RefreshWithoutMatchingHistoryKeepsTheLocalMessageVisible()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        f.Wire.History.Enqueue(Turns());

        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, snapshot.Notice);
        Assert.Contains(snapshot.Entries, entry =>
            entry.Kind == AskOpenClawEntryKind.User && entry.Text == "Fix WhatsApp" && !entry.IsHistory && entry.OutcomeUnknown);

        var localEntry = Assert.Single(snapshot.Entries, entry =>
            entry.Kind == AskOpenClawEntryKind.User && entry.Text == "Fix WhatsApp" &&
            !entry.IsHistory && entry.OutcomeUnknown);
        var projected = AskOpenClawChatDataProvider.Project(snapshot, _ => string.Empty, Status)
            .Timelines[AskOpenClawChatDataProvider.ThreadId].Entries;
        var userRow = Assert.Single(projected, item => item.Id == "ask-" + localEntry.Id);
        var userIndex = projected.IndexOf(userRow);
        var outcomeRow = projected[userIndex + 1];
        Assert.Equal(ChatTimelineItemKind.Status, outcomeRow.Kind);
        Assert.Equal(ChatTone.Warning, outcomeRow.Tone);
        Assert.Equal(OutcomeUnknownLabel, outcomeRow.Text);
    }

    [Fact]
    public async Task UnknownOutcome_LaterAcceptedTurnDoesNotResolveIt()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        f.Wire.History.Enqueue(Turns());
        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        f.Wire.Chat.Enqueue(Reply("""{"reply":"Checking Telegram"}"""));
        Assert.True(await f.Conversation.SendMessageAsync("Check Telegram"));

        f.Wire.History.Enqueue(Turns(("user", "Check Telegram"), ("assistant", "Checking Telegram")));
        f.Wire.Epoch = 2;
        await f.Conversation.OnConnectionChangedAsync(helperIsVisible: true);

        var entries = f.Conversation.Snapshot().Entries;
        Assert.Equal(["Check Telegram", "Checking Telegram", "Fix WhatsApp"], entries.Select(entry => entry.Text));
        Assert.True(entries[^1].OutcomeUnknown);
    }

    [Fact]
    public async Task UnknownOutcome_PreviousSuccessfulIdenticalSendDoesNotHideUnknownMessage()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Reply("""{"reply":"First accepted"}"""));
        Assert.True(await f.Conversation.SendMessageAsync("yes"));

        f.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        f.Wire.History.Enqueue(Turns(("user", "yes")));

        Assert.False(await f.Conversation.SendMessageAsync("yes"));

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, snapshot.Notice);
        Assert.Contains(snapshot.Entries, entry =>
            entry.Kind == AskOpenClawEntryKind.User && entry.Text == "yes" &&
            !entry.IsHistory && entry.OutcomeUnknown);
    }

    [Fact]
    public async Task DisconnectMidTurn_RejoinsOnTheNewConnectionWithoutResend()
    {
        var f = await Fixture.ReadyAsync();
        var turn = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Wire.Chat.Enqueue(_ => turn.Task);
        var send = f.Conversation.SendMessageAsync("Fix WhatsApp");

        f.Wire.Connected = false;
        f.Wire.Epoch = null;
        await f.Conversation.OnConnectionChangedAsync();
        turn.SetException(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.ConnectionLost));
        await send;
        Assert.Equal(AskOpenClawPhase.Disconnected, f.Conversation.Snapshot().Phase);

        f.Wire.Connected = true;
        f.Wire.Epoch = 2;
        await f.Conversation.OnConnectionChangedAsync();

        Assert.Equal(["history", "welcome", "message", "welcome", "history"], f.Wire.Kinds());
        Assert.Equal([2L, 2L], f.Wire.Sent.Skip(3).Select(sent => sent.Epoch));
        Assert.Equal("s1", f.Wire.Sent[3].Params["sessionId"]!.GetValue<string>());
        Assert.True(f.Conversation.Snapshot().InputEnabled);
    }

    [Fact]
    public async Task ReplacedClientWithTheSameEpoch_RefreshesTheConversation()
    {
        var f = await Fixture.ReadyAsync();
        var replacement = DispatchProxy.Create<IOperatorGatewayClient, AskWire>();
        f.Client = replacement;

        await f.Conversation.OnConnectionChangedAsync();

        Assert.Equal(["history"], ((AskWire)(object)replacement).Kinds());
    }

    [Fact]
    public async Task ReconnectWithALiveStep_RejoinsBeforeTheStepAcceptsInput()
    {
        var f = await Fixture.ReadyAsync(TextStep);
        f.Wire.Epoch = 2;

        await f.Conversation.OnConnectionChangedAsync();

        Assert.Equal(["history", "welcome", "welcome", "history"], f.Wire.Kinds());
        Assert.Equal("""{"sessionId":"s1"}""", f.Wire.Sent[2].Params.ToJsonString());
        var snapshot = f.Conversation.Snapshot();
        Assert.Null(snapshot.Step);
        Assert.True(snapshot.InputEnabled);
    }

    [Fact]
    public async Task NotSent_RemovesRowAndRestoresTheText()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestNotSentException("closed")));
        var revision = f.Conversation.Snapshot().DraftRevision;

        Assert.False(await f.Conversation.SendMessageAsync("  Fix WhatsApp "));

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.NotSent, snapshot.Notice);
        Assert.Equal("Fix WhatsApp", snapshot.Draft);
        Assert.True(snapshot.DraftRevision > revision);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Kind == AskOpenClawEntryKind.User);
        Assert.True(snapshot.InputEnabled);
    }

    [Theory]
    [InlineData("not-written")]
    [InlineData("invalid-request")]
    [InlineData("inference-unavailable")]
    [InlineData("session-invalidated")]
    public async Task RefusedTurn_WhenTheComposerHoldsNewerText_KeepsBothAsANotSentRow(string refusal)
    {
        var f = await Fixture.ReadyAsync();
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Wire.Chat.Enqueue(_ => reply.Task);

        var send = f.Conversation.SendMessageAsync("Fix WhatsApp");
        f.Type("Newer question");
        reply.SetException(refusal switch
        {
            "not-written" => new GatewayRequestNotSentException("closed"),
            "invalid-request" => GatewayRequestErrors.Create("stale", "INVALID_REQUEST", null),
            "inference-unavailable" => Detail(GatewayRequestErrors.SystemAgentInferenceUnavailable),
            _ => GatewayRequestErrors.Create("helper error", "INVALID_REQUEST", GatewayRequestErrors.SystemAgentSessionInvalidated),
        });
        Assert.False(await send);

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal("Newer question", snapshot.Draft);
        var refused = Assert.Single(snapshot.Entries, entry => entry.Text == "Fix WhatsApp");
        Assert.True(refused.NotSent);
        Assert.False(refused.IsHistory || refused.OutcomeUnknown);
        Assert.Single(f.Wire.Sent, sent => sent.Params.ContainsKey("message"));

        var projected = AskOpenClawChatDataProvider.Project(snapshot, _ => string.Empty, Status)
            .Timelines[AskOpenClawChatDataProvider.ThreadId].Entries;
        var row = projected.IndexOf(Assert.Single(projected, item => item.Id == "ask-" + refused.Id));
        Assert.Equal(
            (ChatTimelineItemKind.Status, ChatTone.Warning, NotSentLabel),
            (projected[row + 1].Kind, projected[row + 1].Tone, projected[row + 1].Text));
    }

    [Fact]
    public async Task RestoredText_SurvivesComposerUpdatesSentBeforeTheComposerShowedIt()
    {
        var f = await Fixture.ReadyAsync();
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Wire.Chat.Enqueue(_ => reply.Task);
        var send = f.Conversation.SendMessageAsync("Fix WhatsApp");
        var composerRevision = f.Conversation.Snapshot().DraftRevision;
        f.Conversation.UpdateDraft(string.Empty, composerRevision);
        reply.SetException(new GatewayRequestNotSentException("closed"));
        Assert.False(await send);

        // The composer, still empty, reports another change before it shows the restored text.
        f.Conversation.UpdateDraft(string.Empty, composerRevision);
        Assert.Equal("Fix WhatsApp", f.Conversation.Snapshot().Draft);
        Assert.DoesNotContain(f.Conversation.Snapshot().Entries, entry => entry.Text == "Fix WhatsApp");

        // The user types before the restored text is shown: keep both.
        f.Conversation.UpdateDraft("Newer question", composerRevision);
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal("Newer question", snapshot.Draft);
        Assert.True(Assert.Single(snapshot.Entries, entry => entry.Text == "Fix WhatsApp").NotSent);

        f.Type("Newer question, edited");
        Assert.Single(f.Conversation.Snapshot().Entries, entry => entry.Text == "Fix WhatsApp");
    }

    [Fact]
    public async Task SyncRefusal_TheComposerKeepsTheText_NeedsNoRow()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestNotSentException("closed")));
        var composerRevision = f.Conversation.Snapshot().DraftRevision;
        await using var provider = new AskOpenClawChatDataProvider(f.Conversation, _ => string.Empty, Status);

        await Assert.ThrowsAsync<ChatSendRejectedException>(
            () => provider.SendMessageAsync(AskOpenClawChatDataProvider.ThreadId, "Fix\nWhatsApp"));

        // A rejected send leaves its text in the composer, which reports it when sending ends.
        f.Conversation.UpdateDraft("Fix\rWhatsApp ", composerRevision);
        f.Conversation.UpdateDraft("Fix\rWhatsApp now", composerRevision);

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal("Fix\rWhatsApp now", snapshot.Draft);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Kind == AskOpenClawEntryKind.User);
    }

    [Fact]
    public async Task RestoredText_ShownByTheComposer_NeedsNoRow()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestNotSentException("closed")));
        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        f.Type("Fix WhatsApp");
        f.Type(string.Empty);

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(string.Empty, snapshot.Draft);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Text == "Fix WhatsApp");
    }

    [Fact]
    public async Task Unavailable_TreatsTheTurnAsUnknownAndRejoinsWithoutResending()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(GatewayRequestErrors.Create("Persist failed", "UNAVAILABLE", null)));
        f.Wire.History.Enqueue(Turns());

        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, snapshot.Notice);
        Assert.Equal(string.Empty, snapshot.Draft);
        Assert.Contains(snapshot.Entries, entry => entry.Text == "Fix WhatsApp" && entry.OutcomeUnknown);
        Assert.Equal(["history", "welcome", "message", "welcome", "history"], f.Wire.Kinds());
    }

    [Fact]
    public async Task InferenceUnavailableOnSend_RemovesTheRowAndRestoresTheText()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentInferenceUnavailable)));

        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.AiUnavailable, snapshot.Notice);
        Assert.Equal("Fix WhatsApp", snapshot.Draft);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Kind == AskOpenClawEntryKind.User);
        Assert.True(snapshot.CanRetry);
        Assert.Equal(["history", "welcome", "message"], f.Wire.Kinds());
    }

    [Fact]
    public async Task InferenceUnavailable_DisablesInputAndRetrySendsOnlyTheWelcome()
    {
        var f = new Fixture();
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentInferenceUnavailable)));

        await f.Conversation.ActivateAsync();

        var failed = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawPhase.NeedsRetry, failed.Phase);
        Assert.Equal(AskOpenClawNotice.AiUnavailable, failed.Notice);
        Assert.True(failed.CanRetry);
        Assert.False(failed.InputEnabled);
        Assert.False(await f.Conversation.SendMessageAsync("hello"));

        await f.Conversation.RetryAsync();

        Assert.Equal(["history", "welcome", "welcome"], f.Wire.Kinds());
        var ready = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.None, ready.Notice);
        Assert.True(ready.InputEnabled);
    }

    [Fact]
    public async Task SessionInvalidatedWhileUnavailable_KeepsTheTurnUnknownAndMintsANewIdOnce()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentSessionInvalidated)));

        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        Assert.Equal("s2", f.Conversation.SessionId);
        Assert.Equal(["history", "welcome", "message", "welcome"], f.Wire.Kinds());
        Assert.Equal("""{"sessionId":"s2"}""", f.Wire.Sent[^1].Params.ToJsonString());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.ReplyUnknown, snapshot.Notice);
        Assert.Equal(string.Empty, snapshot.Draft);
        Assert.Contains(snapshot.Entries, entry => entry.Text == "Fix WhatsApp" && entry.OutcomeUnknown);
        Assert.True(snapshot.InputEnabled);
    }

    [Fact]
    public async Task InferenceUnavailableAfterAnUnknownTurn_ShowsAiUnavailableAndKeepsTheRowUnknown()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentSessionInvalidated)));
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentInferenceUnavailable)));

        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));

        Assert.Equal(["history", "welcome", "message", "welcome"], f.Wire.Kinds());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.AiUnavailable, snapshot.Notice);
        Assert.True(snapshot.CanRetry);
        Assert.Contains(snapshot.Entries, entry => entry.Text == "Fix WhatsApp" && entry.OutcomeUnknown);
    }

    [Fact]
    public async Task ReconnectAfterAiUnavailableRejoin_ClearsTheNoticeAndKeepsTheRowUnknown()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentInferenceUnavailable)));
        Assert.False(await f.Conversation.SendMessageAsync("Fix WhatsApp"));
        Assert.Equal(AskOpenClawNotice.AiUnavailable, f.Conversation.Snapshot().Notice);

        f.Wire.Epoch = 2;
        await f.Conversation.OnConnectionChangedAsync();

        Assert.Equal(["history", "welcome", "message", "welcome", "welcome", "history"], f.Wire.Kinds());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.None, snapshot.Notice);
        Assert.True(snapshot.InputEnabled);
        Assert.Contains(snapshot.Entries, entry => entry.Text == "Fix WhatsApp" && entry.OutcomeUnknown);
    }

    [Fact]
    public async Task SessionInvalidatedRefusal_ReturnsTheAnswerAndMintsANewIdOnce()
    {
        var f = await Fixture.ReadyAsync(TextStep);
        f.Wire.Chat.Enqueue(Throw(GatewayRequestErrors.Create(
            "helper error", "INVALID_REQUEST", GatewayRequestErrors.SystemAgentSessionInvalidated)));

        Assert.False(await f.Conversation.SendMessageAsync("Ada"));

        Assert.Equal("s2", f.Conversation.SessionId);
        Assert.Equal(["history", "welcome", "wizard", "welcome"], f.Wire.Kinds());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.SessionRestarted, snapshot.Notice);
        Assert.Equal("Ada", snapshot.Draft);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Kind == AskOpenClawEntryKind.User);
    }

    [Fact]
    public async Task SessionInvalidatedAgain_StopsForRetryInsteadOfLooping()
    {
        var f = new Fixture();
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentSessionInvalidated)));
        f.Wire.Chat.Enqueue(Throw(Detail(GatewayRequestErrors.SystemAgentSessionInvalidated)));

        await f.Conversation.ActivateAsync();

        Assert.Equal(["history", "welcome", "welcome"], f.Wire.Kinds());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawPhase.NeedsRetry, snapshot.Phase);
        Assert.Equal(AskOpenClawNotice.Failed, snapshot.Notice);
    }

    [Fact]
    public async Task GatewaySwitch_DropsLateResultsAndStartsANewSession()
    {
        var f = await Fixture.ReadyAsync();
        var turn = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Wire.Chat.Enqueue(_ => turn.Task);
        var send = f.Conversation.SendMessageAsync("Fix WhatsApp");

        f.Scope = "gateway-b";
        f.Wire.Epoch = 7;
        await f.Conversation.OnConnectionChangedAsync();
        turn.SetResult(Json("""{"sessionId":"s1","reply":"Old gateway reply","action":"exit"}"""));
        Assert.False(await send);

        var switched = f.Conversation.Snapshot();
        Assert.Empty(switched.Entries);
        Assert.Null(f.Conversation.TakePendingAction());
        Assert.Equal("s2", f.Conversation.SessionId);

        await f.Conversation.ActivateAsync();
        Assert.Equal("s2", f.Wire.Sent[^1].Params["sessionId"]!.GetValue<string>());
        Assert.Equal(7L, f.Wire.Sent[^1].Epoch);
        Assert.Equal(["Welcome"], f.Conversation.Snapshot().Entries.Select(entry => entry.Text));
    }

    [Fact]
    public async Task GatewaySwitch_VisibleHelperReactivatesAndLoadsNewScope()
    {
        var f = await Fixture.ReadyAsync();
        f.Type("Gateway A draft");
        f.Scope = "gateway-b";
        f.Wire.Epoch = 7;
        f.Wire.History.Enqueue(Turns(("user", "Gateway B history")));
        f.Wire.Chat.Enqueue(Reply("""{"reply":"Welcome to Gateway B"}"""));

        await f.Conversation.OnConnectionChangedAsync(helperIsVisible: true);

        var snapshot = f.Conversation.Snapshot();
        Assert.Equal("s2", f.Conversation.SessionId);
        Assert.Equal(AskOpenClawPhase.Ready, snapshot.Phase);
        Assert.Equal(string.Empty, snapshot.Draft);
        Assert.Equal(["Gateway B history", "Welcome to Gateway B"], snapshot.Entries.Select(entry => entry.Text));
        Assert.Equal(["history", "welcome", "history", "welcome"], f.Wire.Kinds());
    }

    [Fact]
    public async Task SensitiveStep_SendsUntrimmedValueButNeverKeepsOrEchoesIt()
    {
        var f = new Fixture();
        f.Wire.History.Enqueue(Turns(("user", " <redacted secret> ")));
        f.Wire.Chat.Enqueue(Reply("""{"reply":"Paste the key","step":{"id":"key","type":"text","sensitive":true}}"""));
        await f.Conversation.ActivateAsync();

        f.Type("sk-secret");
        var masked = f.Conversation.Snapshot();
        Assert.True(masked.SensitiveInput);
        Assert.Equal(string.Empty, masked.Draft);
        Assert.Equal(AskOpenClawEntryKind.SensitiveReply, masked.Entries[0].Kind);
        Assert.Equal(string.Empty, masked.Entries[0].Text);

        await f.Conversation.SendMessageAsync(" sk-secret ");

        Assert.Equal(
            """{"sessionId":"s1","wizardAnswer":{"stepId":"key","value":" sk-secret "}}""",
            f.Wire.Sent[^1].Params.ToJsonString());
        var sent = f.Conversation.Snapshot();
        Assert.Contains(sent.Entries, entry => entry.Kind == AskOpenClawEntryKind.SensitiveReply && !entry.IsHistory);
        Assert.DoesNotContain(sent.Entries, entry => entry.Text.Contains("sk-secret", StringComparison.Ordinal));
        Assert.Equal(string.Empty, sent.Draft);
    }

    [Fact]
    public async Task SensitiveInput_RestoresOnlyWhenTheSameContextWasDefinitelyNotSent()
    {
        const string secret = "sk-private";
        const string welcome = """{"reply":"Enter the key","step":{"id":"key","type":"text","sensitive":true}}""";
        var notSent = await Fixture.ReadyAsync(welcome);
        var before = notSent.Conversation.Snapshot();
        var contextKey = AskOpenClawChatDataProvider.SensitiveInputContextKey(before);
        var sessionId = notSent.Conversation.SessionId;
        notSent.Wire.Chat.Enqueue(Throw(new GatewayRequestNotSentException("closed")));

        var sent = await notSent.Conversation.SendMessageAsync(secret);
        var after = notSent.Conversation.Snapshot();

        Assert.False(sent);
        Assert.True(AskOpenClawChatDataProvider.ShouldRestoreSensitiveInput(
            sessionId, contextKey, sent, after, notSent.Conversation.SessionId));
        Assert.Equal(string.Empty, after.Draft);
        Assert.DoesNotContain(after.Entries, entry => entry.Text.Contains(secret, StringComparison.Ordinal));

        var unknown = await Fixture.ReadyAsync(welcome);
        var unknownBefore = unknown.Conversation.Snapshot();
        var unknownContextKey = AskOpenClawChatDataProvider.SensitiveInputContextKey(unknownBefore);
        var unknownSessionId = unknown.Conversation.SessionId;
        unknown.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        unknown.Wire.Chat.Enqueue(Reply(welcome));

        var unknownSent = await unknown.Conversation.SendMessageAsync(secret);
        var unknownAfter = unknown.Conversation.Snapshot();

        Assert.False(unknownSent);
        Assert.False(AskOpenClawChatDataProvider.ShouldRestoreSensitiveInput(
            unknownSessionId, unknownContextKey, unknownSent, unknownAfter, unknown.Conversation.SessionId));
        Assert.DoesNotContain(unknownAfter.Entries, entry => entry.Text.Contains(secret, StringComparison.Ordinal));

        var restarted = before with
        {
            Step = null,
            SensitiveInput = false,
            Notice = AskOpenClawNotice.SessionRestarted,
        };
        Assert.False(AskOpenClawChatDataProvider.ShouldRestoreSensitiveInput(
            sessionId, string.Empty, sent: false, restarted, currentSessionId: "s2"));
    }

    [Theory]
    [InlineData("config set models.providers.openai.apiKey sk-test", "config set <redacted secret>")]
    [InlineData("Set Config a.b=sk-test", "config set <redacted secret>")]
    [InlineData("config set gateway.auth.tokensk-test please", "config set <redacted secret>")]
    [InlineData("\uFEFFconfig set a.b sk-test", "config set <redacted secret>")]
    [InlineData("config\uFEFFset a.b sk-test", "config set <redacted secret>")]
    [InlineData("config set-ref a.b env:KEY", "config set-ref a.b env:KEY")]
    [InlineData("how do I config set a.b", "how do I config set a.b")]
    public async Task ConfigSetEcho_HidesTheValueButSendsTheTypedCommand(string typed, string echo)
    {
        var f = await Fixture.ReadyAsync();

        await f.Conversation.SendMessageAsync($" {typed} ");

        Assert.Equal(typed, f.Wire.Sent[^1].Params["message"]!.GetValue<string>());
        Assert.Contains(f.Conversation.Snapshot().Entries, entry =>
            entry.Kind == AskOpenClawEntryKind.User && !entry.IsHistory && entry.Text == echo);
    }

    [Fact]
    public async Task ConfigSetEcho_StaysHiddenOnAnUnknownRowAndReturnsTypedWhenNotSent()
    {
        const string command = "config set channels.telegram.botToken 123:abc";
        const string echo = "config set <redacted secret>";
        var unknown = await Fixture.ReadyAsync();
        unknown.Wire.Chat.Enqueue(Throw(new GatewayRequestOutcomeUnknownException(
            SystemAgentChatClient.ChatMethod, GatewayRequestOutcomeUnknownReason.DeadlineExpired)));
        unknown.Wire.History.Enqueue(Turns(("user", echo)));

        Assert.False(await unknown.Conversation.SendMessageAsync(command));

        Assert.Equal(["history", "welcome", "message", "welcome", "history"], unknown.Wire.Kinds());
        var entries = unknown.Conversation.Snapshot().Entries;
        Assert.Contains(entries, entry => entry.OutcomeUnknown && entry.Text == echo);
        Assert.DoesNotContain(entries, entry => entry.Text.Contains("123:abc", StringComparison.Ordinal));

        var notSent = await Fixture.ReadyAsync();
        notSent.Wire.Chat.Enqueue(Throw(new GatewayRequestNotSentException("closed")));
        Assert.False(await notSent.Conversation.SendMessageAsync(command));
        Assert.Equal(command, notSent.Conversation.Snapshot().Draft);
    }

    [Fact]
    public async Task StepWinsOverQuestion_AndUnsupportedStepBlocksTextButCanBeCancelled()
    {
        var f = new Fixture();
        f.Wire.Chat.Enqueue(Reply("""
            {"reply":"Pick","step":{"id":"k","type":"select","options":[{"value":"a","label":"A"}]},
             "question":{"id":"q","header":"H","question":"Q?","options":[{"label":"Yes"}]}}
            """));
        await f.Conversation.ActivateAsync();
        var select = f.Conversation.Snapshot();
        Assert.Equal("k", select.Step!.Id);
        Assert.Null(select.Question);
        Assert.False(select.InputEnabled);
        Assert.False(select.CanCancelStep);

        var unsupported = await Fixture.ReadyAsync("""{"reply":"?","step":{"id":"u","type":"hologram"}}""",
            capabilities: [SystemAgentChatClient.WizardCancelCapability]);
        var snapshot = unsupported.Conversation.Snapshot();
        Assert.True(snapshot.StepUnsupported);
        Assert.False(snapshot.InputEnabled);
        Assert.True(snapshot.CanCancelStep);
        Assert.False(await unsupported.Conversation.SendMessageAsync("free text"));

        await unsupported.Conversation.CancelStepAsync("u");
        Assert.Equal("""{"sessionId":"s1","wizardCancel":{"stepId":"u"}}""", unsupported.Wire.Sent[^1].Params.ToJsonString());
        Assert.Equal(AskOpenClawEntryKind.StepCancel, unsupported.Conversation.Snapshot().Entries[^2].Kind);
    }

    [Fact]
    public async Task UnsupportedAndEmptySelectStepsOfferControlUiWhenCancellationIsUnavailable()
    {
        var unsupported = await Fixture.ReadyAsync("""{"reply":"?","step":{"id":"u","type":"hologram"}}""");
        var unsupportedSnapshot = unsupported.Conversation.Snapshot();
        Assert.True(unsupportedSnapshot.StepUnsupported);
        Assert.False(unsupportedSnapshot.CanCancelStep);
        Assert.True(AskOpenClawChatDataProvider.NeedsControlUi(unsupportedSnapshot, unsupportedSnapshot.Step!));

        var emptySelect = await Fixture.ReadyAsync(
            """{"reply":"Choose an option","step":{"id":"s","type":"select","options":[]}}""");
        var emptySnapshot = emptySelect.Conversation.Snapshot();
        Assert.False(emptySnapshot.StepUnsupported);
        Assert.Equal(SystemAgentChatStepKind.Select, emptySnapshot.Step!.Kind);
        Assert.Empty(emptySnapshot.Step.Options);
        Assert.False(emptySnapshot.CanCancelStep);
        Assert.True(AskOpenClawChatDataProvider.NeedsControlUi(emptySnapshot, emptySnapshot.Step));
    }

    [Fact]
    public async Task StepAnswers_SendWizardPayloadsAndLocalizedEchoes()
    {
        var f = await Fixture.ReadyAsync("""{"reply":"Sure?","step":{"id":"c","type":"confirm"}}""");
        f.Wire.Chat.Enqueue(Reply("""
            {"reply":"Pick","step":{"id":"m","type":"multiselect","options":[{"value":1,"label":"One"},{"value":{"x":2},"label":"Two"}]}}
            """));
        f.Wire.Chat.Enqueue(Reply("""{"reply":"Note","step":{"id":"n","type":"note"}}"""));

        await f.Conversation.ConfirmStepAsync("c", true);
        var options = f.Conversation.Snapshot().Step!.Options;
        await f.Conversation.SelectManyStepAsync("m", options);
        await f.Conversation.ContinueStepAsync("n");

        Assert.Equal(
            [
                """{"sessionId":"s1","wizardAnswer":{"stepId":"c","value":true}}""",
                """{"sessionId":"s1","wizardAnswer":{"stepId":"m","value":[1,{"x":2}]}}""",
                """{"sessionId":"s1","wizardAnswer":{"stepId":"n"}}""",
            ],
            f.Wire.Sent.Skip(2).Select(sent => sent.Params.ToJsonString()));
        Assert.Equal(
            [AskOpenClawEntryKind.StepYes, AskOpenClawEntryKind.User, AskOpenClawEntryKind.StepContinue],
            f.Conversation.Snapshot().Entries.Where(entry => entry.Kind != AskOpenClawEntryKind.Assistant).Select(entry => entry.Kind));
        Assert.Contains(f.Conversation.Snapshot().Entries, entry => entry.Text == "One, Two");
    }

    [Fact]
    public async Task MultiSelect_StartsWithTheStepsInitialValues()
    {
        var f = await Fixture.ReadyAsync("""
            {"reply":"Pick","step":{"id":"m","type":"multiselect","initialValue":[{"x":2},"gone"],
             "options":[{"value":1,"label":"One"},{"value":{"x":2},"label":"Two"}]}}
            """);

        Assert.Equal([1], AskOpenClawConversation.InitialPicks(f.Conversation.Snapshot().Step));
    }

    [Fact]
    public async Task QuestionAnswer_SendsOptionReplyAndKeepsTheDraft()
    {
        var f = await Fixture.ReadyAsync("""
            {"reply":"Which?","question":{"id":"q","header":"Channel","question":"Which one?",
             "options":[{"label":"WhatsApp","reply":"Fix WhatsApp"}]}}
            """);
        f.Type("half typed");

        await f.Conversation.AnswerQuestionAsync("q", f.Conversation.Snapshot().Question!.Options[0]);

        Assert.Equal("""{"sessionId":"s1","message":"Fix WhatsApp"}""", f.Wire.Sent[^1].Params.ToJsonString());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal("half typed", snapshot.Draft);
        Assert.Contains(snapshot.Entries, entry => entry.Kind == AskOpenClawEntryKind.User && entry.Text == "WhatsApp");
    }

    [Fact]
    public async Task RejectedTextStep_RestoresTheAnsweredValue()
    {
        var f = await Fixture.ReadyAsync(TextStep);
        f.Wire.Chat.Enqueue(Reply("""{"reply":"Too short","step":{"id":"name","type":"text"}}"""));

        await f.Conversation.SendMessageAsync(" Bo ");

        Assert.Equal("""{"sessionId":"s1","wizardAnswer":{"stepId":"name","value":"Bo"}}""", f.Wire.Sent[^1].Params.ToJsonString());
        Assert.Equal("Bo", f.Conversation.Snapshot().Draft);
    }

    [Fact]
    public async Task RejectedStepAnswer_HidesTheStaleStepAndRejoinsWithoutResending()
    {
        var f = await Fixture.ReadyAsync(TextStep);
        f.Wire.Chat.Enqueue(Throw(GatewayRequestErrors.Create("That wizard step is not awaiting an answer.", "INVALID_REQUEST", null)));

        await f.Conversation.SendMessageAsync("Bo");

        Assert.Equal(["history", "welcome", "wizard", "welcome", "history"], f.Wire.Kinds());
        var snapshot = f.Conversation.Snapshot();
        Assert.Equal(AskOpenClawNotice.Failed, snapshot.Notice);
        Assert.Null(snapshot.Step);
        Assert.True(snapshot.InputEnabled);
        Assert.Equal("Bo", snapshot.Draft);
    }

    [Fact]
    public async Task Handoffs_AreExposedOnceAsPendingActions()
    {
        var f = await Fixture.ReadyAsync();
        f.Wire.Chat.Enqueue(Reply("""{"reply":"Meet Ops","action":"open-agent","agentId":"ops","agentDraft":"hatch"}"""));

        await f.Conversation.SendMessageAsync("Create an agent");

        Assert.Equal(new AskOpenClawPendingAction(AskOpenClawActionKind.OpenAgent, "ops", true), f.Conversation.TakePendingAction());
        Assert.Null(f.Conversation.TakePendingAction());
    }

    [Fact]
    public async Task ChatProvider_ProjectsOneSharedThreadWithLocalizedEchoes()
    {
        var f = new Fixture();
        f.Wire.History.Enqueue(Turns(("user", "hi"), ("user", AskOpenClawConversation.RedactedSecretMarker), ("assistant", "hello")));
        await f.Conversation.ActivateAsync();
        await using var provider = new AskOpenClawChatDataProvider(
            f.Conversation, kind => $"echo:{kind}", Status);

        var snapshot = await provider.LoadAsync();

        var thread = Assert.Single(snapshot.Threads);
        Assert.Equal(AskOpenClawChatDataProvider.ThreadId, thread.Id);
        Assert.Equal(
            new ChatComposeTarget(AskOpenClawChatDataProvider.ThreadId, true, AskOpenClawChatDataProvider.AgentId),
            snapshot.ComposeTarget);
        var timeline = snapshot.Timelines[thread.Id];
        Assert.Equal(
            [
                (ChatTimelineItemKind.User, "hi"),
                (ChatTimelineItemKind.User, "echo:SensitiveReply"),
                (ChatTimelineItemKind.Assistant, "hello"),
                (ChatTimelineItemKind.Assistant, "Welcome"),
            ],
            timeline.Entries.Select(item => (item.Kind, item.Text)));
        Assert.Equal(timeline.Entries.Count, timeline.Entries.Select(item => item.Id).Distinct().Count());
        Assert.False(timeline.TurnActive);

        var offline = f.Conversation.Snapshot() with { Phase = AskOpenClawPhase.Disconnected };
        Assert.False(AskOpenClawChatDataProvider.Project(offline, _ => string.Empty, Status)
            .ComposeTarget.IsReady);
        Assert.True(AskOpenClawChatDataProvider.ComposerState(offline, "Ask").Hidden);
    }

    [Fact]
    public async Task ChatProvider_RejectsMessagesTheConversationRefuses()
    {
        var f = await Fixture.ReadyAsync("""{"reply":"?","step":{"id":"u","type":"hologram"}}""");
        await using var provider = new AskOpenClawChatDataProvider(f.Conversation, _ => string.Empty, Status);

        await Assert.ThrowsAsync<ChatSendRejectedException>(
            () => provider.SendMessageAsync(AskOpenClawChatDataProvider.ThreadId, "free text"));

        Assert.DoesNotContain("message", f.Wire.Kinds());
    }

    [Fact]
    public async Task ChatProvider_AdmitsTurnPublishesThinkingAndStopsAfterDispose()
    {
        var f = await Fixture.ReadyAsync();
        var provider = new AskOpenClawChatDataProvider(f.Conversation, _ => string.Empty, Status);
        var published = new List<ChatDataSnapshot>();
        provider.Changed += (_, e) => { lock (published) published.Add(e.Snapshot); };
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Wire.Chat.Enqueue(_ => reply.Task);

        var send = provider.SendMessageAsync(AskOpenClawChatDataProvider.ThreadId, "Fix WhatsApp");

        Assert.True(send.IsCompletedSuccessfully);
        ChatDataSnapshot thinking;
        lock (published) thinking = published[^1];
        var timeline = thinking.Timelines[AskOpenClawChatDataProvider.ThreadId];
        Assert.True(timeline.TurnActive);
        Assert.Equal(ChatActivity.Working, thinking.Threads[0].Activity);
        Assert.Equal((ChatTimelineItemKind.User, "Fix WhatsApp"), (timeline.Entries[^1].Kind, timeline.Entries[^1].Text));

        await provider.DisposeAsync();
        int countAtDispose;
        lock (published) countAtDispose = published.Count;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Conversation.Changed += (_, _) =>
        {
            if (f.Conversation.Snapshot().Entries[^1].Text == "On it")
                settled.TrySetResult();
        };
        reply.SetResult(Json("""{"sessionId":"s1","reply":"On it"}"""));
        await settled.Task.WaitAsync(SettleTimeout);

        lock (published) Assert.Equal(countAtDispose, published.Count);
        await Assert.ThrowsAsync<ChatSendRejectedException>(
            () => provider.SendMessageAsync(AskOpenClawChatDataProvider.ThreadId, "again"));
        Assert.Single(f.Wire.Sent, sent => sent.Params.ContainsKey("message"));
    }

    [Theory]
    [InlineData("""{"reply":"Hi"}""", false, "Ask", false)]
    [InlineData("""{"reply":"Name?","step":{"id":"n","type":"text","placeholder":"Your name"}}""", false, "Your name", false)]
    [InlineData("""{"reply":"Key?","step":{"id":"k","type":"text","sensitive":true,"placeholder":"sk-..."}}""", true, "Ask", true)]
    [InlineData("""{"reply":"Token?","sensitive":true}""", true, "Ask", true)]
    [InlineData("""{"reply":"Pick","step":{"id":"s","type":"select","options":[{"value":"a","label":"A"}]}}""", true, "Ask", false)]
    [InlineData("""{"reply":"Pick","step":{"id":"s","type":"select","sensitive":true,"options":[{"value":"a","label":"A"}]}}""", true, "Ask", false)]
    [InlineData("""{"reply":"Q","question":{"id":"q","header":"H","question":"Q?","options":[{"label":"Yes"}]}}""", true, "Ask", false)]
    [InlineData("""{"reply":"Q","question":{"id":"q","header":"H","question":"Q?","options":[{"label":"Yes"}],"isOther":true}}""", false, "Ask", false)]
    public async Task ChatProvider_ComposerGivesWayToCardsButKeepsFreeText(string welcome, bool hidden, string placeholder, bool secret)
    {
        var f = await Fixture.ReadyAsync(welcome);
        var snapshot = f.Conversation.Snapshot();

        Assert.Equal(new ChatHelperComposerState(hidden, placeholder), AskOpenClawChatDataProvider.ComposerState(snapshot, "Ask"));
        Assert.Equal(secret, AskOpenClawChatDataProvider.ShowsSecretInput(snapshot));
    }

    [Theory]
    [InlineData(AskOpenClawPhase.Loading)]
    [InlineData(AskOpenClawPhase.NeedsRetry)]
    public async Task ChatProvider_HidesComposerUntilConversationIsReady(AskOpenClawPhase phase)
    {
        var f = await Fixture.ReadyAsync();
        var snapshot = f.Conversation.Snapshot() with { Phase = phase };

        Assert.True(AskOpenClawChatDataProvider.ComposerState(snapshot, "Ask").Hidden);
    }

    private static Func<JsonObject, Task<JsonElement>> Reply(string json) => request =>
    {
        var body = JsonNode.Parse(json)!.AsObject();
        body["sessionId"] ??= request["sessionId"]!.GetValue<string>();
        return Task.FromResult(Json(body.ToJsonString()));
    };

    private static Func<JsonObject, Task<JsonElement>> Turns(params (string Role, string Text)[] turns) => _ =>
        Task.FromResult(Json(new JsonObject
        {
            ["turns"] = new JsonArray(turns.Select(turn => (JsonNode)new JsonObject { ["role"] = turn.Role, ["text"] = turn.Text }).ToArray()),
        }.ToJsonString()));

    private static Func<JsonObject, Task<JsonElement>> Throw(Exception error) => _ => Task.FromException<JsonElement>(error);

    private static string? Status(AskOpenClawEntry entry) =>
        entry.OutcomeUnknown ? OutcomeUnknownLabel : entry.NotSent ? NotSentLabel : null;

    private static Exception Detail(string detailCode) => GatewayRequestErrors.Create("helper error", "UNAVAILABLE", detailCode);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class Fixture
    {
        private int _sessions;

        public Fixture(IReadOnlyList<string>? capabilities = null)
        {
            Client = DispatchProxy.Create<IOperatorGatewayClient, AskWire>();
            Wire = (AskWire)(object)Client;
            Wire.Capabilities = capabilities ?? [];
            Conversation = new AskOpenClawConversation(() => Client, () => Scope, () => $"s{++_sessions}");
        }

        public IOperatorGatewayClient Client { get; set; }
        public AskWire Wire { get; }
        public AskOpenClawConversation Conversation { get; }
        public string Scope { get; set; } = "gateway-a";

        /// <summary>Composer text from a composer that has applied the latest draft.</summary>
        public void Type(string text) => Conversation.UpdateDraft(text, Conversation.Snapshot().DraftRevision);

        public static async Task<Fixture> ReadyAsync(string? welcome = null, IReadOnlyList<string>? capabilities = null)
        {
            var fixture = new Fixture(capabilities);
            if (welcome is not null)
                fixture.Wire.Chat.Enqueue(Reply(welcome));
            await fixture.Conversation.ActivateAsync();
            return fixture;
        }
    }

    public sealed record SentRequest(string Method, JsonObject Params, long Epoch);

    /// <summary>Scripted openclaw.chat wire. Unscripted calls answer with an empty history or a "Welcome" reply.</summary>
    public class AskWire : DispatchProxy
    {
        public bool Connected { get; set; } = true;
        public long? Epoch { get; set; } = 1;
        public IReadOnlyList<string> Capabilities { get; set; } = [];
        public List<SentRequest> Sent { get; } = [];
        public Queue<Func<JsonObject, Task<JsonElement>>> Chat { get; } = new();
        public Queue<Func<JsonObject, Task<JsonElement>>> History { get; } = new();

        /// <summary>history, welcome, message, or wizard for each request, in send order.</summary>
        public IReadOnlyList<string> Kinds()
        {
            lock (Sent)
            {
                return Sent.Select(sent =>
                    sent.Method == SystemAgentChatClient.HistoryMethod ? "history"
                    : sent.Params.ContainsKey("message") ? "message"
                    : sent.Params.ContainsKey("wizardAnswer") || sent.Params.ContainsKey("wizardCancel") ? "wizard"
                    : "welcome").ToArray();
            }
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_IsConnectedToGateway": return Connected;
                case "get_AdvertisedServerMethods": return new[] { SystemAgentChatClient.ChatMethod, SystemAgentChatClient.HistoryMethod };
                case "get_GrantedOperatorScopes": return new[] { SystemAgentChatClient.RequiredScope };
                case "get_AdvertisedServerCapabilities": return Capabilities;
                case "get_SessionMutationConnectionEpoch": return Epoch;
                case "SendBoundedRequestOnConnectionAsync":
                    var name = (string)args![0]!;
                    var parameters = JsonNode.Parse(((JsonNode)args[1]!).ToJsonString())!.AsObject();
                    Func<JsonObject, Task<JsonElement>>? next;
                    lock (Sent)
                    {
                        Sent.Add(new SentRequest(name, parameters, (long)args[2]!));
                        (name == SystemAgentChatClient.ChatMethod ? Chat : History).TryDequeue(out next);
                    }
                    next ??= name == SystemAgentChatClient.ChatMethod ? Reply("""{"reply":"Welcome"}""") : Turns();
                    return next(parameters);
                default: throw new NotSupportedException($"Unexpected Ask OpenClaw client call: {method.Name}");
            }
        }
    }
}
