using System.Net;
using System.Text;

namespace OpenClaw.Shared.Dashboards;

public enum BoardWidgetDocumentFailure
{
    /// <summary>The view ticket was rejected (HTTP 401): refetch the board for a new ticket.</summary>
    Unauthorized,
    /// <summary>Timeout, 408, or 5xx: retry later.</summary>
    Unavailable,
    /// <summary>Any other rejection or an oversized document.</summary>
    Rejected,
}

public sealed class BoardWidgetDocumentException(BoardWidgetDocumentFailure failure, string message)
    : Exception(message)
{
    public BoardWidgetDocumentFailure Failure { get; } = failure;
}

/// <summary>
/// Fetches ticketed widget HTML from the active Gateway, like upstream
/// <c>BoardWidgetSandboxHost.fetchDocument</c>. The URL must already have
/// passed <see cref="BoardWidgetUrlPolicy.TryResolveFrameUrl"/>. Redirects are
/// not followed so a document can never come from another origin.
/// </summary>
public sealed class BoardWidgetDocumentLoader : IDisposable
{
    /// <summary>Upstream <c>WIDGET_HTML_MAX_UTF8_BYTES</c>.</summary>
    public const int MaxDocumentBytes = 10 * 1024 * 1024;

    /// <summary>Default terminal deadline, matching ordinary Gateway reads.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_BOARD_WIDGET_LOAD_TIMEOUT_SECONDS"), out var seconds) && seconds > 0
            ? seconds
            : 30);

    private readonly HttpClient _http;
    private readonly HttpClient _directHttp;

    public BoardWidgetDocumentLoader(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        // Loopback view tickets must never reach an inherited process proxy.
        // Remote Gateways retain their existing proxy policy.
        _directHttp = handler is not null ? _http : new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Loopback names, including <c>*.localhost</c> and a trailing DNS dot, stay off the
    /// process proxy. <see cref="Uri.IsLoopback"/> misses those names. Other hosts keep it.
    /// The ASCII <see cref="Uri.IdnHost"/> is classified, as in the same-origin check.
    /// </summary>
    internal static bool UsesDirectConnection(Uri documentUrl) =>
        BoardWidgetUrlPolicy.IsLoopbackHost(documentUrl.IdnHost.Trim().TrimEnd('.'));

    /// <summary>
    /// Windows name lookup does not resolve <c>*.localhost</c> aliases such as
    /// <c>app.localhost</c>. Those names are requested from 127.0.0.1, and the original
    /// Host is kept. The name <c>localhost</c>, including a trailing dot, and literal
    /// loopback addresses stay as written so the stack can still choose IPv6.
    /// </summary>
    internal static Uri DirectRequestUri(Uri documentUrl)
    {
        if (!UsesDirectConnection(documentUrl))
            return documentUrl;
        var host = documentUrl.IdnHost.Trim().TrimEnd('.');
        var literalHost = host.Trim('[', ']');
        if (IPAddress.TryParse(literalHost, out var literal) && IPAddress.IsLoopback(literal))
            return documentUrl;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return documentUrl;
        return new UriBuilder(documentUrl) { Host = "127.0.0.1" }.Uri;
    }

    public async Task<string> LoadAsync(Uri documentUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DefaultTimeout);
        HttpResponseMessage response;
        try
        {
            var target = DirectRequestUri(documentUrl);
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (!string.Equals(target.Host, documentUrl.Host, StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Host = documentUrl.IsDefaultPort
                    ? documentUrl.IdnHost
                    : documentUrl.IdnHost + ":" + documentUrl.Port;
            }
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true, NoCache = true };
            var http = UsesDirectConnection(documentUrl) ? _directHttp : _http;
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BoardWidgetDocumentException(BoardWidgetDocumentFailure.Unavailable, "widget content request timed out");
        }
        catch (HttpRequestException ex)
        {
            throw new BoardWidgetDocumentException(BoardWidgetDocumentFailure.Unavailable, $"widget content request failed: {ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                throw new BoardWidgetDocumentException(
                    response.StatusCode == HttpStatusCode.Unauthorized ? BoardWidgetDocumentFailure.Unauthorized
                        : status == 408 || status >= 500 ? BoardWidgetDocumentFailure.Unavailable
                        : BoardWidgetDocumentFailure.Rejected,
                    $"widget content request failed ({status})");
            }
            if (response.Content.Headers.ContentLength is > MaxDocumentBytes)
                throw TooLarge();

            await using var stream = await ReadBodyAsync(() => response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (await ReadBodyAsync(() => stream.ReadAsync(chunk, timeout.Token).AsTask(), cancellationToken).ConfigureAwait(false) is var read and > 0)
            {
                if (buffer.Length + read > MaxDocumentBytes)
                    throw TooLarge();
                buffer.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
    }

    /// <summary>Maps a dropped connection or deadline during the body read to a retryable failure.</summary>
    private static async Task<T> ReadBodyAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BoardWidgetDocumentException(BoardWidgetDocumentFailure.Unavailable, "widget content request timed out");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new BoardWidgetDocumentException(BoardWidgetDocumentFailure.Unavailable, $"widget content request failed: {ex.Message}");
        }
    }

    private static BoardWidgetDocumentException TooLarge() =>
        new(BoardWidgetDocumentFailure.Rejected, "widget HTML exceeds 10 MiB; regenerate a smaller widget");

    public void Dispose()
    {
        if (!ReferenceEquals(_http, _directHttp))
            _directHttp.Dispose();
        _http.Dispose();
    }
}
