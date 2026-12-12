// <summary>
// Lists the model IDs an OpenAI-compatible custom endpoint advertises so the Default model page can pre-fill them.
// It sends one bounded, read-only GET from Windows and never contacts the Gateway or logs credentials.
// Usage:
//   using var lister = new CustomEndpointModelLister();
//   IReadOnlyList<string> ids = await lister.ListModelIdsAsync(new Uri("http://localhost:8000/v1"), apiKey, ct);
// </summary>
using System.Net.Http.Headers;
using System.Text.Json;
using OpenClawTray.Presentation;

namespace OpenClawTray.Services;

/// <summary>
/// Reads <c>GET {baseUrl}/models</c> directly from Windows. A URL that only the Gateway host can
/// reach yields no suggestions; the user can still enter model IDs by hand.
/// </summary>
internal sealed class CustomEndpointModelLister : ICustomEndpointModelLister, IDisposable
{
    private const string TimeoutVariable = "OPENCLAW_CUSTOM_ENDPOINT_MODELS_TIMEOUT_MS";
    // Matches the Gateway's self-hosted discovery default.
    private const int DefaultTimeoutMs = 5_000;
    private const int MaxResponseBytes = 1024 * 1024;

    private readonly HttpClient _client;

    // Redirects would re-send the bearer key to another location; the system proxy stays in effect.
    public CustomEndpointModelLister() : this(new SocketsHttpHandler { AllowAutoRedirect = false }) { }

    internal CustomEndpointModelLister(HttpMessageHandler handler)
    {
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Returns the endpoint's distinct model IDs; throws on transport, HTTP, size, or format failures.</summary>
    public async Task<IReadOnlyList<string>> ListModelIdsAsync(Uri baseUrl, string? apiKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeoutMs());
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelProviderWire.BuildModelListUri(baseUrl));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (apiKey is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        try
        {
            using HttpResponseMessage response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"The endpoint returned HTTP {(int)response.StatusCode}.");
            byte[] payload = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            return ModelProviderWire.ParseModelListIds(document.RootElement);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The endpoint did not list models in time.");
        }
    }

    public void Dispose() => _client.Dispose();

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes)
            throw new InvalidDataException("The endpoint model list exceeds the size limit.");
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new InvalidDataException("The endpoint model list exceeds the size limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static int ReadTimeoutMs()
    {
        string? configured = Environment.GetEnvironmentVariable(TimeoutVariable);
        if (configured is null)
            return DefaultTimeoutMs;
        if (int.TryParse(configured, out int milliseconds) && milliseconds > 0)
            return milliseconds;
        Logger.Warn($"{TimeoutVariable} must be a positive integer; using the default timeout.");
        return DefaultTimeoutMs;
    }
}
