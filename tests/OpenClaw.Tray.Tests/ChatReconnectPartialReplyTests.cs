using System.Security.Cryptography;
using System.Text.Json;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClaw.TestSupport.Gateway;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

/// <summary>Drops the real socket while a reply streams, then reconnects and reads the saved transcript.</summary>
[Collection("Chat telemetry")]
public sealed class ChatReconnectPartialReplyTests
{
    private const string Key = GatewayScenario.EmptySessionKey;
    private const string RunId = "fixture-chat-1";
    private const string SessionId = "fixture-session";
    private const string Prompt = "Check the build.";
    private const string Progress = "Checking the log now.";
    private const string Partial = "The build is healthy";
    private const string Answer = "The build is healthy. All 12 tests pass.";
    private static readonly string Connected = ConnectionStatus.Connected.ToString();
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialReply_GoesOnceTheFullReplyIsSaved(bool afterTool)
    {
        await using var chat = await ReconnectingChat.StartAsync();
        if (afterTool)
        {
            await chat.StreamAsync(Progress);
            await chat.ToolAsync("start");
            await chat.SaveAsync("progress", Progress, toolCallId: "call-0");
            await chat.ToolAsync("result");
        }
        await chat.StreamAsync(Partial);
        await chat.DropAsync(() => chat.Save("answer", Answer));

        string[] expected = afterTool ? [Prompt, Progress, "[tool]", Answer] : [Prompt, Answer];
        Assert.Equal(expected, await chat.RowsAsync());
        await chat.ReloadAsync();
        Assert.Equal(expected, await chat.RowsAsync());
    }

    [Fact]
    public async Task PartialReply_StaysWhenTheGatewayHasNoSavedCopy()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Progress);
        await chat.ToolAsync("start");
        await chat.ToolAsync("result");
        await chat.StreamAsync("Checking");
        await chat.DropAsync(() => chat.Save("progress", Progress, toolCallId: "call-0"));

        Assert.Equal([Prompt, Progress, "[tool]", "Checking"], await chat.RowsAsync());
        await chat.ReloadAsync();
        Assert.Equal([Prompt, Progress, "[tool]", "Checking"], await chat.RowsAsync());
    }

    // The saved reply is an earlier one from the same run that happens to begin with the same words.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialReply_StaysWhileItsRunIsStillGoing(bool dropped)
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial);
        if (dropped)
        {
            chat.InFlightText = Partial;
            await chat.DropAsync(() => chat.Save("earlier", Answer));
        }
        else
        {
            chat.Save("earlier", Answer);
            await chat.ReloadAsync();
        }

        Assert.Contains(Partial, await chat.RowsAsync());
    }

    [Fact]
    public async Task PartialReply_GoesOnceItsRunFinishesAfterTheReconnect()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial);
        chat.InFlightText = Partial;
        await chat.DropAsync();
        chat.InFlightText = null;
        await chat.SaveAsync("answer", Answer);
        await chat.FinishAsync(Answer);
        await chat.ReloadAsync();

        Assert.Equal([Prompt, Answer], await chat.RowsAsync());
    }

    // The Gateway can save the full reply just before the run ends, so the first read after a reconnect may show both.
    [Theory]
    [InlineData("")]
    [InlineData(Partial)]
    public async Task PartialReply_GoesOnceItsRunEndsWhenAnEarlierReadAlreadyHadTheFullReply(string inFlightText)
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial);
        chat.InFlightText = inFlightText;
        await chat.DropAsync(() => chat.Save("answer", Answer));
        await chat.DropAsync(() => chat.InFlightText = null);

        Assert.Equal([Prompt, Answer], await chat.RowsAsync());
        await chat.ReloadAsync();
        Assert.Equal([Prompt, Answer], await chat.RowsAsync());
    }

    [Fact]
    public async Task PartialProgressNote_StaysWhenTheFinalAnswerBeginsWithTheSameWords()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial, phase: "commentary");
        await chat.DropAsync(() => chat.Save("answer", Answer, phase: "final_answer"));

        Assert.Contains(Partial, await chat.RowsAsync());
    }

    [Fact]
    public async Task PartialReply_StaysWhenItCarriesAnAttachment()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial, attachment: new { type = "image", url = "https://example.invalid/chart.png", fileName = "chart.png", mimeType = "image/png" });
        await chat.DropAsync(() => chat.Save("answer", Answer));

        Assert.Contains(Partial, await chat.RowsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedReply_Stays(bool gatewaySavedItAsStopped)
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial);
        if (!gatewaySavedItAsStopped)
            await chat.Provider.StopResponseAsync(Key);
        await chat.DropAsync(() => chat.Save("answer", Answer, stopped: gatewaySavedItAsStopped));

        Assert.Contains(Partial, await chat.RowsAsync());
    }

    // A model that says it is not finished replies twice in one run with no tool between. The Gateway saves the failed
    // second reply as its own row, and chat shows that row only as "Response was stopped" (agent-loop.ts, 2026.12.24).
    [Theory]
    [InlineData(false, "error")]
    [InlineData(false, "aborted")]
    [InlineData(true, "error")]
    [InlineData(true, "aborted")]
    public async Task SecondReply_StaysWhenItBeginsLikeTheFirstAndItsRunFails(bool firstSavedOffline, string stopReason)
    {
        const string first = "Done. I also updated the docs.";
        const string second = "Done.";
        await using var chat = await ReconnectingChat.StartAsync();
        if (firstSavedOffline)
            await chat.DropAsync(() => chat.Save("first", first), readHistory: false);
        else
        {
            await chat.StreamAsync(first);
            await chat.SaveAsync("first", first);
            await chat.ClearPreviewAsync();
        }
        await chat.StreamAsync(second);
        await chat.DropAsync(() => chat.Save("second", second, stopReason: stopReason));

        Assert.Equal([Prompt, first, second], await chat.RowsAsync());
        await chat.ReloadAsync();
        Assert.Equal([Prompt, first, second], await chat.RowsAsync());
    }

    [Fact]
    public async Task CutOffProgressReply_StaysWhenItsRunFailsLater()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync("Checking");
        await chat.DropAsync(() =>
        {
            chat.Save("progress", Progress, toolCallId: "call-0");
            chat.Save("answer", Partial, stopReason: "error");
        });

        Assert.Equal([Prompt, Progress, "[tool]", "Checking"], await chat.RowsAsync());
    }

    // With a failure notice for the run, the Gateway returns the failed reply as an ordinary row.
    [Fact]
    public async Task FailedReply_ShowsOnceWhenTheGatewayAlsoSavedAFailureNotice()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial);
        await chat.DropAsync(() =>
        {
            chat.Save("answer", Answer, stopReason: null);
            chat.Save("failure", "The run failed.", role: "custom", stopReason: null);
        });

        Assert.Equal([Prompt, Answer], await chat.RowsAsync());
    }

    [Fact]
    public async Task SavedReplies_StayWhenOneBeginsWithTheOther()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.SaveAsync("first", Partial);
        await chat.ToolAsync("start");
        await chat.ToolAsync("result");
        await chat.SaveAsync("second", Answer);
        await chat.DropAsync();

        var replies = (await chat.RowsAsync()).Where(row => row is Partial or Answer);
        Assert.Equal([Partial, Answer], replies);
    }

    private sealed class ReconnectingChat : IAsyncDisposable
    {
        private readonly TempDirectory _temp = new();
        private readonly List<object> _saved = [];
        private FixtureGatewayServer _server = null!;
        private OpenClawGatewayClient _client = null!;
        private GatewayClientChatBridge _bridge = null!;

        public OpenClawChatDataProvider Provider { get; private set; } = null!;
        public string? InFlightText { get; set; }

        public static async Task<ReconnectingChat> StartAsync()
        {
            var chat = new ReconnectingChat();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            chat._server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateBrowse(allowChatSend: true), token);
            chat._server.OverrideSessionListRead(_ => new
                { sessions = new[] { new { key = Key, sessionId = SessionId, status = "done", hasActiveRun = false } } });
            chat._server.OverrideChatRead("chat.history", _ => chat.History());
            chat._client = new OpenClawGatewayClient(chat._server.Endpoint.AbsoluteUri, token, NullLogger.Instance,
                identityPath: chat._temp.Combine("identity"), ignoreStoredDeviceToken: true, persistHandshakeDeviceTokens: false);
            chat._bridge = new GatewayClientChatBridge(chat._client);
            chat.Provider = new OpenClawChatDataProvider(chat._bridge, null, chat._temp.Combine("tools.json"),
                chat._temp.Combine("attachments.json"), chat._temp.Combine("last-chat.json"));
            await chat._client.ConnectAsync();
            await chat.WaitForAsync(_ => chat.Provider.GetSessionId(Key) == SessionId);
            await chat.Provider.LoadAsync();
            await chat.ReloadAsync();
            await chat.Provider.SendMessageAsync(Key, Prompt);
            await chat.SaveAsync("prompt", Prompt, role: "user");
            await chat._server.PublishChatRunEventAsync(Key, RunId, "lifecycle", new { phase = "start" });
            return chat;
        }

        private static object Text(string text, string? phase) => phase is null
            ? new { type = "text", text }
            : new { type = "text", text, textSignature = JsonSerializer.Serialize(new { v = 1, id = phase, phase }) };

        public async Task StreamAsync(string text, string? phase = null, object? attachment = null)
        {
            object[] content = attachment is null ? [Text(text, phase)] : [Text(text, phase), attachment];
            await _server.PublishChatContentAsync(Key, RunId, content, isFinal: false);
            await WaitForAsync(snapshot => snapshot.Timelines[Key].Entries.Any(row => row.Text == text));
        }

        public Task ClearPreviewAsync() => _server.PublishChatPreviewClearedAsync(Key, RunId);

        public async Task FinishAsync(string text)
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _client.ChatMessageReceived += (_, message) =>
            {
                if (message.IsFinal && string.IsNullOrEmpty(message.OpenClawId))
                    finished.TrySetResult();
            };
            await _server.PublishChatRunEventAsync(Key, RunId, "lifecycle", new { phase = "end" });
            await _server.PublishChatFinalAsync(Key, RunId, text);
            await finished.Task.WaitAsync(StepTimeout);
        }

        public Task ToolAsync(string phase) => _server.PublishSessionToolEventAsync(Key, RunId, phase == "start"
            ? new { phase, name = "exec", toolCallId = "call-0", args = new { command = "dir" } }
            : new { phase, name = "exec", toolCallId = "call-0", result = new { content = "ok" } });

        public object Save(string id, string text, string role = "assistant", string? toolCallId = null,
            bool stopped = false, string? phase = null, string? stopReason = "stop")
        {
            object[] content = toolCallId is null
                ? [Text(text, phase)]
                : [Text(text, phase),
                    new { type = "toolCall", id = toolCallId, name = "exec", arguments = new { command = "dir" } }];
            lock (_saved)
            {
                var seq = _saved.Count + 1;
                var message = new
                {
                    role, content, timestamp = DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds(),
                    stopReason = role != "assistant" ? null : toolCallId is null ? stopReason : "toolUse",
                    customType = role == "custom" ? "run-failed-before-reply" : null,
                    openclawRunError = role == "custom" ? new { runId = RunId, summary = text } : null,
                    openclawAbort = stopped ? new { aborted = true, origin = "rpc", runId = RunId } : null,
                    __openclaw = new { id, seq, runId = RunId, transcriptPosition = new { source = "fixture-transcript", rawSeq = seq } },
                };
                _saved.Add(message);
                return new { sessionKey = Key, sessionId = SessionId, runId = RunId, messageId = id, messageSeq = seq, message };
            }
        }

        public Task SaveAsync(string id, string text, string role = "assistant", string? toolCallId = null) =>
            _server.PublishTranscriptEventAsync("session.message", Save(id, text, role, toolCallId));

        /// <summary>
        /// Closes the socket, lets the Gateway carry on unseen, then waits for the automatic reconnect to show history.
        /// Like the chat window, it asks for history on every change until the new connection answers. Without a history
        /// read, it returns once both sides have the new connection.
        /// </summary>
        public async Task DropAsync(Action? whileOffline = null, bool readHistory = true)
        {
            var offline = WaitForAsync(snapshot => snapshot.ConnectionStatus != Connected);
            var connects = _server.Requests.Count(request => request.Method == "connect");
            await _server.CloseConnectionsAsync();
            whileOffline?.Invoke();
            await offline;
            if (!readHistory)
            {
                await _server.WaitForCompletedRequestAsync("connect", occurrence: connects + 1).WaitAsync(StepTimeout);
                await WaitForAsync(snapshot => snapshot.ConnectionStatus == Connected);
                return;
            }
            var before = Revision(await Provider.LoadAsync());
            void Ask(object? sender, ChatDataChangedEventArgs args)
            {
                if (args.Snapshot.ConnectionStatus == Connected)
                    _ = Provider.LoadHistoryAsync(Key);
            }
            Provider.Changed += Ask;
            try
            {
                await WaitForAsync(snapshot => Revision(snapshot) > before);
            }
            finally
            {
                Provider.Changed -= Ask;
            }
        }

        /// <summary>
        /// Applies two reads, because the first can have started before this call. It waits for each one, because
        /// requests made while a read is still finishing share the next read.
        /// </summary>
        public async Task ReloadAsync()
        {
            for (var read = 0; read < 2; read++)
            {
                var before = Revision(await Provider.LoadAsync());
                await Provider.LoadHistoryAsync(Key, force: true).WaitAsync(StepTimeout);
                await WaitForAsync(snapshot => Revision(snapshot) > before);
            }
        }

        private static long Revision(ChatDataSnapshot snapshot) => snapshot.HistoryRevisions?.GetValueOrDefault(Key) ?? 0;
        public async Task<string[]> RowsAsync() => (await Provider.LoadAsync()).Timelines[Key].Entries
            .Where(row => row.Kind is ChatTimelineItemKind.User or ChatTimelineItemKind.Assistant or ChatTimelineItemKind.ToolCall)
            .Select(row => row.Kind == ChatTimelineItemKind.ToolCall ? "[tool]" : row.Text).ToArray();

        private async Task WaitForAsync(Func<ChatDataSnapshot, bool> condition)
        {
            var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Check(object? sender, ChatDataChangedEventArgs args)
            {
                if (condition(args.Snapshot))
                    met.TrySetResult();
            }
            Provider.Changed += Check;
            try
            {
                if (!condition(await Provider.LoadAsync()))
                    await met.Task.WaitAsync(StepTimeout);
            }
            finally
            {
                Provider.Changed -= Check;
            }
        }
        private object History()
        {
            lock (_saved)
            {
                return InFlightText is null
                    ? new { sessionKey = Key, sessionId = SessionId, messages = _saved.ToArray() }
                    : new
                    {
                        sessionKey = Key, sessionId = SessionId, messages = _saved.ToArray(),
                        sessionInfo = new { key = Key, status = "running", hasActiveRun = true, activeRunIds = new[] { RunId } },
                        inFlightRun = new { runId = RunId, text = InFlightText },
                    };
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisconnectAsync();
            await Provider.DisposeAsync();
            _bridge.Dispose();
            _client.Dispose();
            await _server.DisposeAsync();
            _temp.Dispose();
        }
    }
}
