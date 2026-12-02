using System.Net;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

// Drives the Add gateway connection test with a fake HTTP handler that holds the request in flight.
public sealed class AddGatewayConnectivityTestTests
{
    private const string Url = "ws://gateway.test:18789";

    // Save & connect and Back both call StopConnectivityTest while a request may still be pending.
    [Fact]
    public async Task StoppedWhileInFlight_ShowsNothingAfterTheRequestFinishes()
    {
        var harness = new Harness();
        Assert.True(harness.Test.Schedule(Url));
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        harness.Test.Stop();
        harness.Handler.Release(HttpStatusCode.OK);
        await harness.Test.Current.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, harness.TestingCount);
        Assert.Empty(harness.Results);
    }

    // A successful save, or switching to a saved gateway, closes the form before the request returns.
    [Fact]
    public async Task FormClosedWhileInFlight_ShowsNothingAfterTheRequestFinishes()
    {
        var harness = new Harness();
        Assert.True(harness.Test.Schedule(Url));
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        harness.FormOpen = false;
        harness.Handler.Release(HttpStatusCode.OK);
        await harness.Test.Current.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(harness.Results);
    }

    // LostFocus on the URL box can fire after the form closes.
    [Fact]
    public void ScheduleWhileFormClosed_StartsNothing()
    {
        var harness = new Harness { FormOpen = false };

        Assert.False(harness.Test.Schedule(Url));
        Assert.Equal(0, harness.Handler.RequestCount);
    }

    [Fact]
    public async Task OpenForm_ReportsTheResult()
    {
        var harness = new Harness();
        Assert.True(harness.Test.Schedule(Url));
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        harness.Handler.Release(HttpStatusCode.OK);
        await harness.Test.Current.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([(GatewayProbeOutcome.Reachable, (int?)null)], harness.Results);
    }

    // An HttpClient timeout throws TaskCanceledException without cancelling the caller's token.
    [Fact]
    public async Task HttpClientTimeout_ReportsUnreachable()
    {
        var harness = new Harness(requestTimeout: TimeSpan.FromMilliseconds(50));
        Assert.True(harness.Test.Schedule(Url));

        await harness.Test.Current.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([(GatewayProbeOutcome.Unreachable, (int?)null)], harness.Results);
        Assert.Equal(2, harness.Handler.RequestCount);
    }

    // The /health fallback failing must not hide the base URL's own status code.
    [Fact]
    public async Task BaseErrorStatusThenHealthFailure_ReportsTheBaseStatus()
    {
        var results = new List<(GatewayProbeOutcome, int?)>();
        var test = new AddGatewayConnectivityTest(
            isFormOpen: () => true,
            onTesting: () => { },
            onCompleted: (outcome, status) => results.Add((outcome, status)),
            createClient: () => new HttpClient(new BaseErrorThenHealthFailureHandler()),
            debounce: TimeSpan.Zero);

        Assert.True(test.Schedule(Url));
        await test.Current.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([(GatewayProbeOutcome.ErrorStatus, (int?)503)], results);
    }

    private sealed class Harness
    {
        public Harness(TimeSpan? requestTimeout = null)
        {
            Handler = new BlockingHandler(ignoreCancellation: requestTimeout is null);
            Test = new AddGatewayConnectivityTest(
                isFormOpen: () => FormOpen,
                onTesting: () => TestingCount++,
                onCompleted: (outcome, status) => Results.Add((outcome, status)),
                createClient: () => new HttpClient(Handler, disposeHandler: false) { Timeout = requestTimeout ?? TimeSpan.FromSeconds(30) },
                debounce: TimeSpan.Zero);
        }

        public BlockingHandler Handler { get; }
        public AddGatewayConnectivityTest Test { get; }
        public bool FormOpen { get; set; } = true;
        public int TestingCount { get; private set; }
        public List<(GatewayProbeOutcome, int?)> Results { get; } = [];
    }

    // Holds every request until Release. Ignoring cancellation models a slow gateway that answers after Stop.
    // The response is pre-buffered so HttpClient's own content read cannot observe the cancelled token; only
    // the connection test's final check can keep a stopped test silent.
    private sealed class BlockingHandler(bool ignoreCancellation) : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpStatusCode> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requestCount;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RequestCount => Volatile.Read(ref _requestCount);

        public void Release(HttpStatusCode status) => _release.TrySetResult(status);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            Entered.TrySetResult();
            var status = ignoreCancellation ? await _release.Task : await _release.Task.WaitAsync(cancellationToken);
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent([]) };
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
    }

    private sealed class BaseErrorThenHealthFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.AbsolutePath == "/health"
                ? throw new HttpRequestException("connection reset")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
