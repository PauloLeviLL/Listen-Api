using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Listen.Api.Infrastructure.ListenBrainz;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class ListenBrainzClientTests
{
    private const string SeedMbid = "20244d07-534f-4eff-b4d4-930878889970";

    [Fact]
    public async Task GetArtistRadioAsync_DeserializesAndPreservesProvenance()
    {
        var handler = new StubHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/1/lb-radio/artist/" + SeedMbid, request.RequestUri!.AbsolutePath);
            Assert.Contains("mode=medium", request.RequestUri.Query);
            Assert.Contains("max_similar_artists=7", request.RequestUri.Query);
            Assert.Contains("max_recordings_per_artist=4", request.RequestUri.Query);
            Assert.Contains("pop_begin=10", request.RequestUri.Query);
            Assert.Contains("pop_end=90", request.RequestUri.Query);
            return Task.FromResult(JsonResponse("""
                {
                  "f4abc0b5-3f7a-4eff-8f78-ac078dbce533": [
                    {
                      "recording_mbid": "8f3471b5-7e6a-48da-86a9-c1c07a0f47ae",
                      "similar_artist_mbid": "f4abc0b5-3f7a-4eff-8f78-ac078dbce533",
                      "similar_artist_name": "Billie Eilish",
                      "total_listen_count": 12345
                    }
                  ]
                }
                """));
        });
        using var client = CreateClient(handler);

        var candidates = await client.GetArtistRadioAsync(SeedMbid,
            new ListenBrainzRadioQuery("medium", 7, 4, 10, 90));

        var candidate = Assert.Single(candidates);
        Assert.Equal("8f3471b5-7e6a-48da-86a9-c1c07a0f47ae", candidate.RecordingMbid);
        Assert.Equal("f4abc0b5-3f7a-4eff-8f78-ac078dbce533", candidate.SimilarArtistMbid);
        Assert.Equal("Billie Eilish", candidate.SimilarArtistName);
        Assert.Equal(12345, candidate.TotalListenCount);
        Assert.Equal(SeedMbid, candidate.SeedArtistMbid);
        Assert.Equal("listenbrainz-lb-radio", candidate.DiscoverySource);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task GetArtistRadioAsync_EmptyResponseReturnsEmpty(string json)
    {
        using var client = CreateClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(json))));

        var result = await client.GetArtistRadioAsync(SeedMbid);

        Assert.Empty(result);
    }

    [Theory]
    [InlineData("not-an-mbid")]
    [InlineData("")]
    public async Task GetArtistRadioAsync_InvalidSeedMbidThrowsWithoutRequest(string mbid)
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("Request should not be sent."));
        using var client = CreateClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetArtistRadioAsync(mbid));
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task GetArtistRadioAsync_HttpErrorThrowsWithStatus()
    {
        using var client = CreateClient(new StubHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));

        var exception = await Assert.ThrowsAsync<ListenBrainzApiException>(
            () => client.GetArtistRadioAsync(SeedMbid));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [Fact]
    public async Task GetArtistRadioAsync_RateLimitPreservesRetryAfter()
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(8));
        using var client = CreateClient(new StubHandler((_, _) => Task.FromResult(response)));

        var exception = await Assert.ThrowsAsync<ListenBrainzApiException>(
            () => client.GetArtistRadioAsync(SeedMbid));

        Assert.Equal(HttpStatusCode.TooManyRequests, exception.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(8), exception.RetryAfter);
    }

    [Fact]
    public async Task GetArtistRadioAsync_Http200ApiErrorThrows()
    {
        using var client = CreateClient(new StubHandler((_, _) => Task.FromResult(
            JsonResponse("{\"error\": \"unavailable\", \"message\": \"try later\"}"))));

        var exception = await Assert.ThrowsAsync<ListenBrainzApiException>(
            () => client.GetArtistRadioAsync(SeedMbid));

        Assert.Equal(HttpStatusCode.OK, exception.StatusCode);
        Assert.Contains("try later", exception.Message);
    }

    [Fact]
    public async Task GetArtistRadioAsync_TimeoutIsDistinguishedFromCancellation()
    {
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return JsonResponse("{}");
        });
        using var client = CreateClient(handler, timeout: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<ListenBrainzTimeoutException>(() => client.GetArtistRadioAsync(SeedMbid));
    }

    [Fact]
    public async Task GetArtistRadioAsync_CallerCancellationPropagates()
    {
        var handler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return JsonResponse("{}");
        });
        using var client = CreateClient(handler, timeout: TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetArtistRadioAsync(SeedMbid, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task GetArtistRadioAsync_CachesBySeedAndQueryParameters()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(JsonResponse("{}")));
        using var client = CreateClient(handler, cacheMinutes: 1);

        await client.GetArtistRadioAsync(SeedMbid);
        await client.GetArtistRadioAsync(SeedMbid);
        await client.GetArtistRadioAsync(SeedMbid, new ListenBrainzRadioQuery("medium"));

        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task GetArtistRadioAsync_RespectsSharedMinimumRequestInterval()
    {
        var requestTimes = new List<DateTimeOffset>();
        var handler = new StubHandler((_, _) =>
        {
            lock (requestTimes)
                requestTimes.Add(DateTimeOffset.UtcNow);
            return Task.FromResult(JsonResponse("{}"));
        });
        var sharedGate = new ListenBrainzRequestGate(TimeSpan.FromSeconds(1));
        using var firstClient = CreateClient(handler, gate: sharedGate);
        using var secondClient = CreateClient(handler, gate: sharedGate);

        await firstClient.GetArtistRadioAsync(SeedMbid);
        await secondClient.GetArtistRadioAsync("96351496-268f-4ef2-8f7d-768cffdef190");

        Assert.Equal(2, requestTimes.Count);
        Assert.True(requestTimes[1] - requestTimes[0] >= TimeSpan.FromMilliseconds(900));
    }

    [Fact]
    public async Task GetArtistRadioAsync_UsesApplicationUserAgent()
    {
        HttpRequestHeaders? requestHeaders = null;
        var handler = new StubHandler((request, _) =>
        {
            requestHeaders = request.Headers;
            return Task.FromResult(JsonResponse("{}"));
        });
        using var client = CreateClient(handler);

        await client.GetArtistRadioAsync(SeedMbid);

        Assert.NotNull(requestHeaders);
        Assert.Contains(requestHeaders!.UserAgent, item => item.Product?.Name == "Listen");
        Assert.Contains(requestHeaders.UserAgent, item => item.Comment?.Contains("contact@example.test") == true);
    }

    private static ListenBrainzClient CreateClient(
        HttpMessageHandler handler,
        TimeSpan? timeout = null,
        int cacheMinutes = 0,
        TimeSpan? minimumInterval = null,
        ListenBrainzRequestGate? gate = null)
    {
        var config = new ListenBrainzOptions
        {
            CacheMinutes = cacheMinutes,
            UserAgentContact = "contact@example.test",
            MinimumRequestInterval = minimumInterval ?? TimeSpan.FromSeconds(1),
            TimeoutSeconds = 2
        };
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(config.BaseUrl),
            Timeout = timeout ?? TimeSpan.FromSeconds(2)
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Listen/1.0.0 (contact@example.test)");
        return new ListenBrainzClient(
            httpClient,
            Options.Create(config),
            new MemoryCache(new MemoryCacheOptions()),
            gate ?? new ListenBrainzRequestGate(config.MinimumRequestInterval));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responseFactory)
        : HttpMessageHandler
    {
        private int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            return responseFactory(request, cancellationToken);
        }
    }
}
