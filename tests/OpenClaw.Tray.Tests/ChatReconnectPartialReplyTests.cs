using System.Security.Cryptography;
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

    [Fact]
    public async Task PartialReply_StaysWhenItCarriesAnAttachment()
    {
        await using var chat = await ReconnectingChat.StartAsync();
        await chat.StreamAsync(Partial, new { type = "image", url = "https://example.invalid/chart.png", fileName = "chart.png", mimeType = "image/png" });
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

        public async Task StreamAsync(string text, params object[] attachments)
        {
            await _server.PublishChatContentAsync(Key, RunId, [new { type = "text", text }, .. attachments], isFinal: false);
            await WaitForAsync(snapshot => snapshot.Timelines[Key].Entries.Any(row => row.Text == text));
        }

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

        public object Save(string id, string text, string role = "assistant", string? toolCallId = null, bool stopped = false)
        {
            object[] content = toolCallId is null
                ? [new { type = "text", text }]
                : [new { type = "text", text },
                    new { type = "toolCall", id = toolCallId, name = "exec", arguments = new { command = "dir" } }];
            lock (_saved)
            {
                var seq = _saved.Count + 1;
                var message = new
                {
                    role, content, timestamp = DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds(),
                    stopReason = role != "assistant" ? null : toolCallId is null ? "stop" : "toolUse",
                    openclawAbort = stopped ? new { aborted = true, origin = "rpc", runId = RunId } : null,
                    __openclaw = new { id, seq, runId = RunId, transcriptPosition = new { source = "fixture-transcript", rawSeq = seq } },
                };
                _saved.Add(message);
                return new { sessionKey = Key, sessionId = SessionId, runId = RunId, messageId = id, messageSeq = seq, message };
            }
        }

        public Task SaveAsync(string id, string text, string role = "assistant", string? toolCallId = null) =>
            _server.PublishTranscriptEventAsync("session.message", Save(id, text, role, toolCallId));

        /// <summary>Closes the socket, lets the Gateway carry on unseen, then waits for the automatic reconnect.</summary>
        public async Task DropAsync(Action? whileOffline = null)
        {
            var offline = WaitForAsync(snapshot => snapshot.ConnectionStatus != Connected);
            await _server.CloseConnectionsAsync();
            whileOffline?.Invoke();
            await offline;
            await WaitForAsync(snapshot => snapshot.ConnectionStatus == Connected);
            await ReloadAsync();
        }

        /// <summary>
        /// Returns once a history read that began after this call is applied. A load returns early while another one
        /// runs, so the first new revision can belong to that older read.
        /// </summary>
        public async Task ReloadAsync()
        {
            static long Revision(ChatDataSnapshot snapshot) => snapshot.HistoryRevisions?.GetValueOrDefault(Key) ?? 0;
            var target = Revision(await Provider.LoadAsync()) + 2;
            for (var revision = target - 2; revision < target;)
            {
                var before = revision;
                var applied = WaitForAsync(snapshot => Revision(snapshot) > before);
                await Provider.LoadHistoryAsync(Key, force: true).WaitAsync(StepTimeout);
                await applied;
                revision = Revision(await Provider.LoadAsync());
            }
        }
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
