using System.Net;
using System.Text;
using Listen.Api.Infrastructure.ListenBrainz;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class ListenBrainzTagRadioAndCacheTests
{
    private const string Mbid1 = "11111111-1111-4111-8111-111111111111";
    private const string Mbid2 = "22222222-2222-4222-8222-222222222222";
    private const string Mbid3 = "33333333-3333-4333-8333-333333333333";

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];
        public int CallCount => RequestedUris.Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri!);
            return respond(request, cancellationToken);
        }
    }

    private static ListenBrainzClient CreateClient(
        FakeHandler handler,
        ListenBrainzOptions? options = null,
        IMemoryCache? cache = null)
    {
        var opts = options ?? new ListenBrainzOptions
        {
            TagRadioCacheMinutes = 360,
            MetadataCacheMinutes = 1440,
            MinimumRequestInterval = TimeSpan.FromSeconds(1)
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.listenbrainz.org") };
        return new ListenBrainzClient(
            http,
            Options.Create(opts),
            cache ?? new MemoryCache(new MemoryCacheOptions()),
            new ListenBrainzRequestGate(TimeSpan.Zero));
    }

    [Fact]
    public async Task GetTagRadioAsync_SerializesRepeatedSortedNormalizedTagsAndParsesResponse()
    {
        var json = $$"""
            [
              { "recording_mbid": "{{Mbid1}}", "percent": 82.5, "tag_count": 14 },
              { "recording_mbid": "not-a-uuid", "percent": 10.0, "tag_count": 1 },
              { "recording_mbid": "{{Mbid2}}", "percent": 65.0, "tag_count": 9 }
            ]
            """;
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));
        using var client = CreateClient(handler);

        var query = new ListenBrainzTagRadioQuery(
            Tags: [" Progressive Metal ", "rock", "ROCK"],
            Operator: "and",
            Count: 20,
            PopularityBegin: 10,
            PopularityEnd: 90);

        var result = await client.GetTagRadioAsync(query);

        Assert.Equal(2, result.Count);
        Assert.Equal(Mbid1, result[0].RecordingMbid);
        Assert.Equal(82.5, result[0].Percent);
        Assert.Equal(14, result[0].TagCount);
        Assert.Equal("AND", result[0].Operator);
        Assert.Equal(new[] { "progressive metal", "rock" }, result[0].QueryTags);

        var uri = handler.RequestedUris.Single().Query;
        Assert.Contains("tag=progressive%20metal&tag=rock", uri, StringComparison.Ordinal);
        Assert.Contains("operator=AND", uri, StringComparison.Ordinal);
        Assert.Contains("count=20", uri, StringComparison.Ordinal);
        Assert.Contains("pop_begin=10", uri, StringComparison.Ordinal);
        Assert.Contains("pop_end=90", uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetTagRadioAsync_ReusesCacheRegardlessOfTagOrderOrCase()
    {
        var json = $$"""[{ "recording_mbid": "{{Mbid1}}", "percent": 50.0, "tag_count": 5 }]""";
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));
        using var client = CreateClient(handler);

        var first = await client.GetTagRadioAsync(new ListenBrainzTagRadioQuery(["Rock", "Metal"], "OR", 10));
        var second = await client.GetTagRadioAsync(new ListenBrainzTagRadioQuery([" metal ", "rock"], "or", 10));

        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task GetTagRadioAsync_HandlesEmptyArray()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        }));
        using var client = CreateClient(handler);

        var result = await client.GetTagRadioAsync(new ListenBrainzTagRadioQuery(["jazz"]));
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetTagRadioAsync_RespectsXRateLimitResetInHeaderOn429()
    {
        var handler = new FakeHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.Add("X-RateLimit-Reset-In", "17");
            return Task.FromResult(response);
        });
        using var client = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<ListenBrainzApiException>(() =>
            client.GetTagRadioAsync(new ListenBrainzTagRadioQuery(["pop"])));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(17), ex.RetryAfter);
    }

    [Fact]
    public async Task GetTagRadioAsync_ThrowsTimeoutExceptionOnNonCallerCancellation()
    {
        var handler = new FakeHandler((_, _) => throw new TaskCanceledException("http timeout"));
        using var client = CreateClient(handler);

        await Assert.ThrowsAsync<ListenBrainzTimeoutException>(() =>
            client.GetTagRadioAsync(new ListenBrainzTagRadioQuery(["mpb"])));
    }

    [Fact]
    public async Task GetRecordingMetadataAsync_CachesPerMbidAndFetchesOnlyMissingOnes()
    {
        var bodies = new List<string>();
        var handler = new FakeHandler(async (request, _) =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            bodies.Add(body);
            var json = bodies.Count == 1
                ? $$"""
                  {
                    "{{Mbid1}}": { "recording": { "name": "Song 1", "length": 180000 } },
                    "{{Mbid2}}": { "recording": { "name": "Song 2", "length": 200000 } }
                  }
                  """
                : $$"""
                  {
                    "{{Mbid3}}": { "recording": { "name": "Song 3", "length": 210000 } }
                  }
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        using var client = CreateClient(handler);

        var first = await client.GetRecordingMetadataAsync([Mbid2, Mbid1]);
        Assert.Equal(2, first.Count);
        Assert.Single(bodies);

        // Segunda chamada pede Mbid1 (já em cache) e Mbid3 (novo): só Mbid3 deve ir à API!
        var second = await client.GetRecordingMetadataAsync([Mbid3, Mbid1]);
        Assert.Equal(2, second.Count);
        Assert.Equal(2, bodies.Count);
        Assert.DoesNotContain(Mbid1, bodies[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Mbid3, bodies[1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OptionsRejectNegativeTagOrMetadataCacheMinutes()
    {
        var invalidTag = new ListenBrainzOptions { TagRadioCacheMinutes = -1 };
        Assert.Throws<InvalidOperationException>(() => invalidTag.Validate());

        var invalidMeta = new ListenBrainzOptions { MetadataCacheMinutes = -1 };
        Assert.Throws<InvalidOperationException>(() => invalidMeta.Validate());
    }
}
