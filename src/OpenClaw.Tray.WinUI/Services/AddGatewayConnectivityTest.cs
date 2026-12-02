// AddGatewayConnectivityTest: owns the Add gateway form's live connection test.
// It debounces URL edits, probes the base URL then /health over HTTP, and reports
// the outcome through callbacks. Stop() cancels the in-flight test, and a result
// is only reported while the form is still open, so a test that outlives Save,
// Back or a saved-gateway switch never shows or announces a stale result. Only
// caller cancellation is silent: an HttpClient timeout is reported as Unreachable.
//
// Usage (from the WinUI page, on the UI thread):
//   _test = new AddGatewayConnectivityTest(
//       isFormOpen: () => _userIntent == UserIntent.AddingGateway,
//       onTesting: () => ShowTesting(),
//       onCompleted: (outcome, status) => ShowAndAnnounce(outcome, status),
//       warn: Logger.Warn);
//   _test.Schedule(DirectUrlBox.Text);   // on each URL edit
//   _test.Stop();                        // when the form closes
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared;

namespace OpenClawTray.Services;

public enum GatewayProbeOutcome { Reachable, ErrorStatus, Unreachable, Failed }

public sealed class AddGatewayConnectivityTest
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(600);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<bool> _isFormOpen;
    private readonly Action _onTesting;
    private readonly Action<GatewayProbeOutcome, int?> _onCompleted;
    private readonly Action<string>? _warn;
    private readonly Func<HttpClient> _createClient;
    private readonly TimeSpan _debounce;
    private CancellationTokenSource? _cts;

    public AddGatewayConnectivityTest(
        Func<bool> isFormOpen,
        Action onTesting,
        Action<GatewayProbeOutcome, int?> onCompleted,
        Action<string>? warn = null,
        Func<HttpClient>? createClient = null,
        TimeSpan? debounce = null)
    {
        _isFormOpen = isFormOpen;
        _onTesting = onTesting;
        _onCompleted = onCompleted;
        _warn = warn;
        _createClient = createClient ?? (() => new HttpClient { Timeout = DefaultRequestTimeout });
        _debounce = debounce ?? DefaultDebounce;
    }

    /// <summary>The in-flight test, for tests that need to await completion.</summary>
    public Task Current { get; private set; } = Task.CompletedTask;

    /// <summary>Cancels any pending test and starts a new one. Returns false when nothing was scheduled.</summary>
    public bool Schedule(string? rawUrl)
    {
        Stop();
        if (!_isFormOpen() || string.IsNullOrWhiteSpace(rawUrl)) return false;
        _cts = new CancellationTokenSource();
        Current = RunAsync(rawUrl, _cts.Token);
        return true;
    }

    // Cancel runs the token's callbacks before returning, so the in-flight test only reads its
    // cancelled state afterwards, which stays valid once the source is disposed.
    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private bool ShouldReport(CancellationToken ct) => !ct.IsCancellationRequested && _isFormOpen();

    // No ConfigureAwait(false): callbacks must run on the caller's (UI) context.
    private async Task RunAsync(string rawUrl, CancellationToken ct)
    {
        try
        {
            if (_debounce > TimeSpan.Zero)
                await Task.Delay(_debounce, ct);
            if (!ShouldReport(ct)) return;
            _onTesting();

            var url = GatewayUrlHelper.NormalizeForWebSocket(rawUrl);
            var httpUrl = url.Replace("ws://", "http://").Replace("wss://", "https://").TrimEnd('/');
            using var http = _createClient();

            var response = await TryGetAsync(http, httpUrl, ct);
            int? baseErrorStatus = null;
            if (response != null && !response.IsSuccessStatusCode)
            {
                // Keep the base status if /health fails, so "Gateway responded with N" still reports it.
                baseErrorStatus = (int)response.StatusCode;
                response.Dispose();
                response = null;
            }
            if (!ShouldReport(ct))
            {
                response?.Dispose();
                return;
            }
            response ??= await TryGetAsync(http, $"{httpUrl}/health", ct);

            using (response)
            {
                if (!ShouldReport(ct)) return;
                if (response == null && baseErrorStatus != null) _onCompleted(GatewayProbeOutcome.ErrorStatus, baseErrorStatus);
                else if (response == null) _onCompleted(GatewayProbeOutcome.Unreachable, null);
                else if (response.IsSuccessStatusCode) _onCompleted(GatewayProbeOutcome.Reachable, null);
                else _onCompleted(GatewayProbeOutcome.ErrorStatus, (int)response.StatusCode);
            }
        }
        // slopwatch-ignore: SW003 Caller cancellation means the form changed or closed; nothing should be shown.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _warn?.Invoke($"Gateway connectivity test failed for {GatewayUrlHelper.SanitizeForDisplay(rawUrl)}: {ex.Message}");
            if (ShouldReport(ct)) _onCompleted(GatewayProbeOutcome.Failed, null);
        }
    }

    private async Task<HttpResponseMessage?> TryGetAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            return await http.GetAsync(url, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"Gateway connectivity probe failed for {GatewayUrlHelper.SanitizeForDisplay(url)}: {ex.Message}");
            return null;
        }
    }
}
