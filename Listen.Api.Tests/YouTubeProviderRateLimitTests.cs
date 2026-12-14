using System.Net;
using System.Net.Http.Headers;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class YouTubeProviderRateLimitTests
{
    [Fact]
    public async Task ExactIdResolutionSharesConcurrentRequestAndHonorsKnownRetryAfter()
    {
        var calls = 0;
        var circuit = new YouTubeRateLimitCircuit(TimeProvider.System);
        var handler = new YouTubeRateLimitCircuitHandler(circuit)
        {
            InnerHandler = new StubHandler(async (_, _) =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(30);
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("rate limited")
                };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
                return response;
            })
        };
        using var client = new HttpClient(handler);
        var provider = new YouTubeProvider(new MemoryCache(new MemoryCacheOptions()), new StubClientFactory(client),
            rateLimitCircuit: circuit);

        var results = await Task.WhenAll(
            Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() => provider.GetTrackByIdAsync("abcdefghijk", "https://api.example")),
            Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() => provider.GetTrackByIdAsync("abcdefghijk", "https://api.example")));

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.All(results, error => Assert.InRange(
            error.RetryAfter!.Value.TotalSeconds,
            44.9,
            45));

        await Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.GetTrackByIdAsync("abcdefghijk", "https://api.example"));
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    private sealed class StubClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
