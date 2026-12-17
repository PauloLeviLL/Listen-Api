using System.Net;
using System.Net.Http.Headers;
using Listen.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class CatalogStreamProxyTests
{
    private const string UpstreamUrl = "https://upstream.example/audio?token=private";

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task SuccessfulUpstreamResponsesAreProxiedWithoutRedirect(HttpStatusCode statusCode)
    {
        HttpRequestMessage? sentRequest = null;
        var factory = CreateFactory((request, _) =>
        {
            sentRequest = request;
            var response = new HttpResponseMessage(statusCode)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
            if (statusCode == HttpStatusCode.PartialContent)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 8);
            return Task.FromResult(response);
        });
        var http = CreateHttpContext();
        http.Request.Headers.Range = "bytes=0-3";

        var result = await CatalogEndpoints.ProxyResolvedStreamAsync(
            http, factory, NullLogger<Listen.Api.Infrastructure.Providers.YouTubeProvider>.Instance, "video-id", UpstreamUrl, false, CancellationToken.None);
        await result.ExecuteAsync(http);

        Assert.Equal((int)statusCode, http.Response.StatusCode);
        Assert.Equal("bytes=0-3", sentRequest?.Headers.Range?.ToString());
        Assert.True(string.IsNullOrEmpty(http.Response.Headers.Location.ToString()));
        if (statusCode == HttpStatusCode.PartialContent)
            Assert.Equal("bytes 0-3/8", http.Response.Headers.ContentRange.ToString());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, ((MemoryStream)http.Response.Body).ToArray());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task UpstreamClientAndServerErrorsBecomeGatewayErrorsWithoutLeakingUrl(HttpStatusCode statusCode)
    {
        var factory = CreateFactory((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)));

        await AssertNoRedirectOrUrlLeakAsync(factory, StatusCodes.Status502BadGateway);
    }

    [Fact]
    public async Task UpstreamRateLimitBecomesServiceUnavailableWithoutLeakingUrl()
    {
        var factory = CreateFactory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));

        await AssertNoRedirectOrUrlLeakAsync(factory, StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task NetworkExceptionBecomesGatewayErrorWithoutLeakingUrl()
    {
        var factory = CreateFactory((_, _) => throw new HttpRequestException($"Failed to reach {UpstreamUrl}"));

        await AssertNoRedirectOrUrlLeakAsync(factory, StatusCodes.Status502BadGateway);
    }

    [Fact]
    public async Task RequestCancellationPropagatesWithoutProducingRedirectOrErrorResponse()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var factory = CreateFactory(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var http = CreateHttpContext();
        http.RequestAborted = cancellation.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogEndpoints.ProxyResolvedStreamAsync(
                http, factory, NullLogger<Listen.Api.Infrastructure.Providers.YouTubeProvider>.Instance, "video-id", UpstreamUrl, false, cancellation.Token));

        Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
        Assert.True(string.IsNullOrEmpty(http.Response.Headers.Location.ToString()));
    }

    private static async Task AssertNoRedirectOrUrlLeakAsync(
        IHttpClientFactory factory,
        int expectedStatus)
    {
        var http = CreateHttpContext();
        var result = await CatalogEndpoints.ProxyResolvedStreamAsync(
            http, factory, NullLogger<Listen.Api.Infrastructure.Providers.YouTubeProvider>.Instance, "video-id", UpstreamUrl, false, CancellationToken.None);
        await result.ExecuteAsync(http);

        Assert.Equal(expectedStatus, http.Response.StatusCode);
        Assert.True(string.IsNullOrEmpty(http.Response.Headers.Location.ToString()));
        var body = ((MemoryStream)http.Response.Body).ToArray();
        Assert.DoesNotContain(UpstreamUrl, System.Text.Encoding.UTF8.GetString(body), StringComparison.Ordinal);
    }

    private static DefaultHttpContext CreateHttpContext()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<JsonOptions>(_ => { });
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
    }

    private static IHttpClientFactory CreateFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        var client = new HttpClient(new StubHandler(send));
        return new StubClientFactory(client);
    }

    private sealed class StubClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
