using System.Text;
using OpenClaw.Connection.LocalAi;
using OpenClaw.TestSupport;

namespace OpenClaw.Connection.Tests;

public sealed class LocalAiPrefixSnapshotTests
{
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(15);

    private const string Chat = """
        {"model":"managed","tools":[{"type":"function","function":{"name":"list"}}],"messages":[{"role":"system","content":"Rules"},{"role":"developer","content":"Style"},{"role":"user","content":"Hi"}]}
        """;
    private static LocalAiPrefixSnapshot? Identify(string chat = Chat, string gateway = "A", string launch = "profile") =>
        LocalAiPrefixSnapshot.TryIdentify(gateway, launch, "managed", Encoding.UTF8.GetBytes(chat));

    [Fact]
    public void IdentityExcludesTurnsAndSeparatesOwnerAndLaunch()
    {
        var expected = Assert.IsType<LocalAiPrefixSnapshot>(Identify());
        Assert.Equal(expected, Identify(Chat.Replace("Hi", "Another private turn")));
        Assert.NotEqual(expected.GatewayNamespace, Identify(gateway: "B")!.GatewayNamespace);
        Assert.NotEqual(expected.FileName, Identify(gateway: "B")!.FileName);
        Assert.NotEqual(expected.FileName, Identify(launch: "new weights")!.FileName);
        Assert.DoesNotContain("Rules", expected.FileName);
    }

    [Theory]
    [InlineData("Rules", "Other rules")]
    [InlineData("Style", "New style")]
    [InlineData("list", "status")]
    [InlineData("developer", "system")]
    public void ChangedPrefixDoesNotSelectOldFile(string before, string after) =>
        Assert.NotEqual(Identify()!.FileName, Identify(Chat.Replace(before, after))!.FileName);

    [Theory]
    [InlineData("managed", "another model")]
    [InlineData("system", "user")]
    [InlineData("\"model\":", "\"model\":\"other\",\"model\":")]
    [InlineData("\"model\":", "\"chat_template\":\"other template\",\"model\":")]
    [InlineData("\"Rules\"", "[]")]
    public void AmbiguousOrUnsupportedRequestIsIneligible(string before, string after) =>
        Assert.Null(Identify(Chat.Replace(before, after)));

    [Theory]
    [InlineData(2, 100, 2)]  // count binds, including the new entry
    [InlineData(9, 7, 3)]    // bytes bind: two 3-byte entries cannot coexist with a 2-byte write
    public void ReservePrunesOnlyGeneratedFilesWithinTheGateway(int entries, long bytes, int size)
    {
        using var temp = new TempDirectory("prefix-budget-");
        var store = new LocalAiPrefixSnapshotStore(new LocalAiPaths(temp.Path), entries, bytes);
        void Put(LocalAiPrefixSnapshot snapshot, int day)
        {
            var dir = Directory.CreateDirectory(store.DirectoryFor(snapshot));
            var path = Path.Combine(dir.FullName, snapshot.FileName);
            File.WriteAllBytes(path, new byte[size]);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc));
        }
        var old = Identify()!;
        var recent = Identify(Chat.Replace("Rules", "Recent"))!;
        var other = Identify(gateway: "B")!;
        var next = Identify(Chat.Replace("Rules", "Next"))!;
        Put(old, 1); Put(recent, 2); Put(other, 3);
        var unrelated = Path.Combine(store.DirectoryFor(old), "unrelated.bin");
        File.WriteAllText(unrelated, "keep");
        Assert.False(store.MakeRoomFor(next, bytes + 1));
        Assert.NotNull(store.TryFind(old));
        Assert.True(store.MakeRoomFor(next, 2));
        Assert.Null(store.TryFind(old));
        Assert.Null(store.TryFind(next));
        Assert.NotNull(store.TryFind(recent));
        Assert.NotNull(store.TryFind(other));
        Assert.Equal("keep", File.ReadAllText(unrelated));
    }

    [Fact]
    public async Task FirstEligibleMissDoesNotFallBackToNewestOrRestoreOverAWarmTurn()
    {
        using var temp = new TempDirectory("lazy-miss-");
        var store = new LocalAiPrefixSnapshotStore(new LocalAiPaths(temp.Path));
        var saved = Identify()!;
        Directory.CreateDirectory(store.DirectoryFor(saved));
        File.WriteAllBytes(Path.Combine(store.DirectoryFor(saved), saved.FileName), [1]);
        var generation = new LocalAiFirstPrefixRestore(store, () => Assert.Fail("Unexpected retirement on miss."));
        Task<bool> Unexpected(string _, CancellationToken ct) => throw new InvalidOperationException("unexpected restore");
        Assert.Equal(LocalAiPrefixRestoreOutcome.Miss, await generation.TryRestoreAsync(Identify(Chat.Replace("Rules", "New")), Unexpected, default));
        Assert.Equal(LocalAiPrefixRestoreOutcome.AlreadyAttempted, await generation.TryRestoreAsync(saved, Unexpected, default));
        var alreadyWarm = new LocalAiFirstPrefixRestore(store, () => Assert.Fail("Unexpected retirement on bypass."));
        Assert.Equal(LocalAiPrefixRestoreOutcome.Ineligible, await alreadyWarm.TryRestoreAsync(null, Unexpected, default));
        Assert.Equal(LocalAiPrefixRestoreOutcome.AlreadyAttempted, await alreadyWarm.TryRestoreAsync(saved, Unexpected, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExactHitUsesOnlyOneRestoreEvenWhileItIsPending(bool success)
    {
        using var temp = new TempDirectory("lazy-hit-");
        var store = new LocalAiPrefixSnapshotStore(new LocalAiPaths(temp.Path));
        var saved = Identify()!;
        Directory.CreateDirectory(store.DirectoryFor(saved));
        File.WriteAllBytes(Path.Combine(store.DirectoryFor(saved), saved.FileName), [1]);
        var generation = new LocalAiFirstPrefixRestore(store, () => Assert.Fail("Unexpected retirement after completion."));
        var terminal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        Task<bool> Restore(string name, CancellationToken token)
        {
            Assert.Equal(saved.FileName, name);
            Assert.Equal(cts.Token, token);
            return terminal.Task;
        }
        var first = generation.TryRestoreAsync(saved, Restore, cts.Token);
        var second = generation.TryRestoreAsync(saved, Restore, cts.Token);
        Assert.False(second.IsCompleted);
        terminal.SetResult(success);
        Assert.Equal(success ? LocalAiPrefixRestoreOutcome.Restored : LocalAiPrefixRestoreOutcome.Failed, await first);
        Assert.Equal(LocalAiPrefixRestoreOutcome.AlreadyAttempted, await second);
    }

    [Theory]
    [InlineData("changed", LocalAiPrefixRestoreOutcome.Miss, 0)]
    [InlineData("refused", LocalAiPrefixRestoreOutcome.Failed, 1)]
    [InlineData("unsupported", LocalAiPrefixRestoreOutcome.Failed, 1)]
    [InlineData("hit", LocalAiPrefixRestoreOutcome.Restored, 1)]
    [InlineData("unknown gateway", LocalAiPrefixRestoreOutcome.Ineligible, 0)]
    public async Task OriginalChatIsForwardedOnceWithCallerAuthAndIdenticalBytes(string scenario, object expected, int restores)
    {
        using var temp = new TempDirectory("prefix-forward-");
        var store = new LocalAiPrefixSnapshotStore(new LocalAiPaths(temp.Path));
        var saved = Identify()!;
        Directory.CreateDirectory(store.DirectoryFor(saved));
        File.WriteAllBytes(Path.Combine(store.DirectoryFor(saved), saved.FileName), [1]);
        var router = new Uri("http://127.0.0.1:18803/");
        string body = scenario == "changed" ? Chat.Replace("Rules", "Other") : Chat;
        int real = 0, attempted = 0;
        using var forwarder = new LocalAiPrefixRouterForwarder(router, "managed", "profile", store, TimeSpan.FromSeconds(5),
            _ => Assert.Fail("A terminal reply or a miss must not retire the router."),
            new DelegateHandler(async (message, ct) =>
            {
                Assert.Equal(router.Authority, message.RequestUri!.Authority);
                Assert.Equal("Bearer fixture", message.Headers.Authorization!.ToString());
                if (message.RequestUri.PathAndQuery == "/slots/0?action=restore")
                {
                    attempted++;
                    if (scenario == "refused") return new(System.Net.HttpStatusCode.Forbidden);
                    if (scenario == "unsupported") return new(System.Net.HttpStatusCode.NotImplemented);
                    string receipt = System.Text.Json.JsonSerializer.Serialize(
                        new { id_slot = 0, filename = saved.FileName, n_restored = 5, n_read = 1500 });
                    return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(receipt) };
                }
                Assert.Equal("/v1/chat/completions", message.RequestUri.AbsolutePath);
                Assert.Equal(body, await message.Content!.ReadAsStringAsync(ct));
                real++;
                return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("fixture result") };
            }));
        using var original = new HttpRequestMessage(HttpMethod.Post, new Uri(router, "/v1/chat/completions"))
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        original.Headers.Authorization = new("Bearer", "fixture");
        var (response, outcome) = await forwarder.ForwardAsync(original, scenario == "unknown gateway" ? null : "A", default);
        using (response) Assert.Equal("fixture result", await response.Content.ReadAsStringAsync());
        Assert.Equal(expected, outcome);
        Assert.Equal(1, real);
        Assert.Equal(restores, attempted);
    }

    [Theory]
    [InlineData("abort")]
    [InlineData("budget")]
    [InlineData("disconnect")]
    [InlineData("gateway timeout")]
    [InlineData("accepted")]
    [InlineData("missing receipt fields")]
    [InlineData("wrong slot")]
    [InlineData("wrong file")]
    [InlineData("no bytes")]
    public async Task UnconfirmedRestoreRetiresOnlyTheAffectedGeneration(string scenario)
    {
        using var temp = new TempDirectory("prefix-abort-");
        var store = new LocalAiPrefixSnapshotStore(new LocalAiPaths(temp.Path));
        var saved = Identify()!;
        Directory.CreateDirectory(store.DirectoryFor(saved));
        File.WriteAllBytes(Path.Combine(store.DirectoryFor(saved), saved.FileName), [1]);
        var router = new Uri("http://127.0.0.1:18803/");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        int chats = 0;
        var retired = new List<LocalAiPrefixRouterForwarder>();
        using var forwarder = new LocalAiPrefixRouterForwarder(router, "managed", "profile", store,
            scenario == "budget" ? StepTimeout / 10 : StepTimeout, retired.Add,
            new DelegateHandler(async (msg, ct) =>
            {
                if (msg.RequestUri!.AbsolutePath == "/v1/chat/completions")
                {
                    Interlocked.Increment(ref chats);
                    return new(System.Net.HttpStatusCode.OK);
                }
                Assert.Equal("/slots/0?action=restore", msg.RequestUri!.PathAndQuery);
                started.SetResult();
                await release.Task.WaitAsync(ct);
                return scenario switch
                {
                    "gateway timeout" => new(System.Net.HttpStatusCode.GatewayTimeout),
                    "accepted" => new(System.Net.HttpStatusCode.Accepted),
                    "disconnect" => throw new HttpRequestException("Connection dropped"),
                    "missing receipt fields" => new(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") },
                    _ => new(System.Net.HttpStatusCode.OK)
                    {
                        Content = System.Net.Http.Json.JsonContent.Create(new
                        {
                            id_slot = scenario == "wrong slot" ? 1 : 0,
                            filename = scenario == "wrong file" ? "other.bin" : saved.FileName,
                            n_restored = 5,
                            n_read = scenario == "no bytes" ? 0 : 1500,
                        }),
                    },
                };
            }));
        static HttpRequestMessage ChatRequest(Uri target) => new(HttpMethod.Post, new Uri(target, "/v1/chat/completions"))
        {
            Content = new StringContent(Chat),
            Headers = { Authorization = new("Bearer", "fixture") },
        };
        using var original = ChatRequest(router);
        using var queued = ChatRequest(router);
        using var later = ChatRequest(router);
        var send = forwarder.ForwardAsync(original, "A", cancel.Token);
        await started.Task.WaitAsync(StepTimeout);
        var waiting = forwarder.ForwardAsync(queued, "A", default);
        Assert.False(waiting.IsCompleted);
        if (scenario == "abort") await cancel.CancelAsync();
        else if (scenario != "budget") release.SetResult();
        if (scenario is "abort" or "budget")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(StepTimeout));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => send.WaitAsync(StepTimeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(StepTimeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => forwarder.ForwardAsync(later, "A", default).WaitAsync(StepTimeout));
        Assert.Equal(0, chats);
        Assert.Same(forwarder, Assert.Single(retired));

        var replacement = new Uri("http://127.0.0.1:18804/");
        using var healthy = new LocalAiPrefixRouterForwarder(replacement, "managed", "profile", store, StepTimeout,
            retired.Add, new DelegateHandler((msg, _) =>
            {
                Assert.Equal(new Uri(replacement, "/v1/chat/completions"), msg.RequestUri);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
            }));
        using var fresh = ChatRequest(replacement);
        var (response, outcome) = await healthy.ForwardAsync(fresh, null, default).WaitAsync(StepTimeout);
        using (response) Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(LocalAiPrefixRestoreOutcome.Ineligible, outcome);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    [Fact]
    public async Task ForwardRequiresTheOwnedPortAndReturnsBeforeReadingTheStream()
    {
        using var temp = new TempDirectory("prefix-stream-");
        var router = new Uri("http://127.0.0.1:18803/");
        int sent = 0;
        using var forwarder = new LocalAiPrefixRouterForwarder(router, "managed", "profile",
            new LocalAiPrefixSnapshotStore(new LocalAiPaths(temp.Path)), TimeSpan.FromSeconds(5),
            _ => Assert.Fail("A read-only probe cannot retire the router."),
            new DelegateHandler((message, ct) =>
            {
                sent++;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new NotBufferedContent() });
            }));
        using var other = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:18804/v1/models");
        await Assert.ThrowsAsync<ArgumentException>(() => forwarder.ForwardAsync(other, null, default));
        Assert.Equal(0, sent);
        using var original = new HttpRequestMessage(HttpMethod.Get, new Uri(router, "/v1/models"));
        var (response, outcome) = await forwarder.ForwardAsync(original, null, default);
        using (response) Assert.IsType<NotBufferedContent>(response.Content);
        Assert.Equal(LocalAiPrefixRestoreOutcome.Ineligible, outcome);
        Assert.Equal(1, sent);
    }

    private sealed class NotBufferedContent : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            throw new InvalidOperationException("Forwarder read the whole response before returning its headers.");
    }
}
