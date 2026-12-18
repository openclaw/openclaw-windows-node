using System.Net;
using System.Text;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public sealed class CustomEndpointModelListerTests
{
    private const string SparkyModels =
        """{"object":"list","data":[{"id":"qwen","object":"model","owned_by":"vllm","max_model_len":262144}]}""";

    [Fact]
    public async Task ListModelIds_GetsModelsUnderBaseUrlWithBearerKey()
    {
        var handler = new StubHandler(() => Json(HttpStatusCode.OK, SparkyModels));
        using var lister = new CustomEndpointModelLister(handler);

        IReadOnlyList<string> ids = await lister.ListModelIdsAsync(new Uri("http://sparky.dmz:8000/v1"), "k", CancellationToken.None);

        Assert.Equal(["qwen"], ids);
        Assert.Equal(new Uri("http://sparky.dmz:8000/v1/models"), handler.Request!.RequestUri);
        Assert.Equal("Bearer k", handler.Request.Headers.Authorization?.ToString());
    }

    [Fact]
    public async Task ListModelIds_SendsNoAuthorizationWithoutKey()
    {
        var handler = new StubHandler(() => Json(HttpStatusCode.OK, SparkyModels));
        using var lister = new CustomEndpointModelLister(handler);

        await lister.ListModelIdsAsync(new Uri("http://sparky.dmz:8000/v1"), null, CancellationToken.None);

        Assert.Null(handler.Request!.Headers.Authorization);
    }

    [Fact]
    public async Task ListModelIds_RejectsHttpErrors()
    {
        using var lister = new CustomEndpointModelLister(new StubHandler(() => Json(HttpStatusCode.Unauthorized, "{}")));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            lister.ListModelIdsAsync(new Uri("http://h/v1"), "bad", CancellationToken.None));
    }

    [Fact]
    public async Task ListModelIds_RejectsOversizedResponses()
    {
        string huge = """{"data":[],"pad":""" + "\"" + new string('x', 1024 * 1024) + "\"}";
        using var lister = new CustomEndpointModelLister(new StubHandler(() => Json(HttpStatusCode.OK, huge)));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            lister.ListModelIdsAsync(new Uri("http://h/v1"), null, CancellationToken.None));
    }

    [Fact]
    public async Task ListModelIds_RejectsOversizedStreamWithoutContentLength()
    {
        // A non-seekable stream has no computable length, like a chunked response.
        using var lister = new CustomEndpointModelLister(new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnknownLengthStream(new byte[(1024 * 1024) + 1])),
        }));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            lister.ListModelIdsAsync(new Uri("http://h/v1"), null, CancellationToken.None));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class UnknownLengthStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(respond());
        }
    }
}
