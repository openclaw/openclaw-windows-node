// Forward one prepared Gateway request to its already verified managed router. This is
// not a listener or a Gateway authenticator. Only an adapter with a verified Gateway
// binding may supply its scope; all other callers supply null.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OpenClaw.Connection.LocalAi;

internal sealed class LocalAiPrefixRouterForwarder : IDisposable
{
    private readonly Uri _router;
    private readonly HttpClient _http;
    private readonly LocalAiFirstPrefixRestore _first;
    private readonly TimeSpan _restoreBudget;
    private readonly string _model;
    private readonly string _launchIdentity;
    private const int MaxInspectableBody = 1 << 20;

    // On lost confirmation the owner must immediately withdraw this instance by identity,
    // then arrange a verified replacement with restore disabled. Never replay a chat here.
    // The notification must not block on requests, throw, or restart the process inline.
    internal LocalAiPrefixRouterForwarder(Uri router, string model, string launchIdentity, LocalAiPrefixSnapshotStore store, TimeSpan restoreBudget,
        Action<LocalAiPrefixRouterForwarder> retireGeneration, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(retireGeneration);
        if (router.Scheme != Uri.UriSchemeHttp || router.Host != "127.0.0.1" || router.UserInfo.Length != 0)
            throw new ArgumentException("Expected the verified IPv4 loopback router.", nameof(router));
        if (restoreBudget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(restoreBudget));
        _router = router;
        _model = model;
        _launchIdentity = launchIdentity;
        _restoreBudget = restoreBudget;
        _first = new(store, () => retireGeneration(this));
        _http = new(handler ?? new SocketsHttpHandler { UseProxy = false, UseCookies = false,
            AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None })
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal async Task<(HttpResponseMessage Response, LocalAiPrefixRestoreOutcome Outcome)> ForwardAsync(
        HttpRequestMessage original, string? authenticatedGatewayBinding, CancellationToken aborted)
    {
        var destination = original.RequestUri;
        if (destination is not { IsAbsoluteUri: true } || destination.Scheme != _router.Scheme ||
            destination.Authority != _router.Authority || destination.UserInfo.Length != 0 || original.Headers.Host is not null)
            throw new ArgumentException("Request does not target the verified router authority.", nameof(original));
        LocalAiPrefixSnapshot? eligible = null;
        if (authenticatedGatewayBinding is not null && original.Method == HttpMethod.Post &&
            destination.PathAndQuery == "/v1/chat/completions" && original.Headers.Authorization is { Scheme: "Bearer", Parameter.Length: > 0 } &&
            original.Content is ByteArrayContent { Headers.ContentLength: > 0 and <= MaxInspectableBody } content)
        {
            var bytes = await content.ReadAsByteArrayAsync(aborted).ConfigureAwait(false);
            if (bytes.Length <= MaxInspectableBody)
                eligible = LocalAiPrefixSnapshot.TryIdentify(authenticatedGatewayBinding, _launchIdentity, _model, bytes);
        }

        // A read-only health/model probe does not consume the cold opportunity. Other
        // methods may change the router's selected model or slot even when not inspectable.
        var outcome = original.Method == HttpMethod.Get || original.Method == HttpMethod.Head
            ? LocalAiPrefixRestoreOutcome.Ineligible
            : await _first.TryRestoreAsync(eligible, async (fileName, ct) =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(_restoreBudget);
            using var restore = new HttpRequestMessage(HttpMethod.Post, new Uri(_router, "/slots/0?action=restore"))
            {
                Content = JsonContent.Create(new { model = _model, filename = fileName }),
            };
            restore.Headers.Authorization = original.Headers.Authorization;
            using var receipt = await _http.SendAsync(restore, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            // The slot endpoint returns 200 after processing. A timeout, proxy failure
            // or acceptance alone cannot establish that the slot is idle.
            if (receipt.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or
                HttpStatusCode.NotImplemented) return false;
            if (receipt.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("The router did not confirm completion of the slot restore.", null, receipt.StatusCode);
            await receipt.Content.LoadIntoBufferAsync(8192, budget.Token).ConfigureAwait(false);
            using var result = JsonDocument.Parse(await receipt.Content.ReadAsByteArrayAsync(budget.Token).ConfigureAwait(false),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = result.RootElement;
            bool Count(string name, out long n)
            {
                n = 0;
                return root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out n);
            }
            if (root.ValueKind != JsonValueKind.Object || !Count("id_slot", out var slot) || slot != 0 ||
                !Count("n_restored", out var tokens) || tokens <= 0 || !Count("n_read", out var bytesRead) || bytesRead <= 0 ||
                !root.TryGetProperty("filename", out var name) || name.ValueKind != JsonValueKind.String ||
                !name.ValueEquals(fileName))
                throw new HttpRequestException("The router receipt did not confirm the requested slot and snapshot.");
            return true;
        }, aborted).ConfigureAwait(false);

        aborted.ThrowIfCancellationRequested();
        var response = await _http.SendAsync(original, HttpCompletionOption.ResponseHeadersRead, aborted).ConfigureAwait(false);
        return (response, outcome);
    }

    public void Dispose() => _http.Dispose();
}
