using System.Net;
using System.Text;
using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class YouTubeSearchAlbumsCacheKeyTests
{
    private const string DeezerAlbumSearchJson = """
        {
          "data": [
            {
              "id": 200,
              "title": "Parachutes",
              "record_type": "album",
              "nb_tracks": 10,
              "cover_xl": "https://img/parachutes.jpg",
              "artist": { "name": "Coldplay" }
            },
            {
              "id": 201,
              "title": "A Rush of Blood to the Head",
              "record_type": "album",
              "nb_tracks": 11,
              "cover_xl": "https://img/arob.jpg",
              "artist": { "name": "Coldplay" }
            }
          ]
        }
        """;

    [Fact]
    public void BuildSearchAlbumsCacheKey_UsesV2ExcludesBaseUrlAndIsolatesQueryAndLimit()
    {
        var key = YouTubeProvider.BuildSearchAlbumsCacheKey("Coldplay", 12);
        Assert.StartsWith("yt:search-albums:v2:", key, StringComparison.Ordinal);
        Assert.DoesNotContain("http", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(YouTubeProvider.BuildSearchAlbumsCacheKey("  coldplay  ", 12), key);
        Assert.NotEqual(key, YouTubeProvider.BuildSearchAlbumsCacheKey("Coldplay", 6));
        Assert.NotEqual(key, YouTubeProvider.BuildSearchAlbumsCacheKey("Radiohead", 12));
    }

    [Fact]
    public void RebindSearchAlbumsStreamUrls_RebindsNestedTracksPreservesMetadataAndImmutability()
    {
        var ytTrack = new YouTubeCatalogTrack("youtube", "srh0000001A", "Yellow", "Coldplay", "Parachutes", 269, "https://img/y.jpg", "https://stale/api/catalog/stream/srh0000001A", TrackNumber: 5);
        var deezerTrack = new YouTubeCatalogTrack("deezer", "777777", "Shiver", "Coldplay", "Parachutes", 299, "https://img/s.jpg", "https://stale/api/catalog/stream/777777", TrackNumber: 2);

        IReadOnlyList<RecommendedAlbumResponse> input =
        [
            new("sa-1", "Parachutes", "Coldplay", "https://img/p.jpg", 10, [ytTrack, deezerTrack], "deezer", "200", TracksLoaded: true),
            new("sa-2", "Viva La Vida", "Coldplay", "https://img/v.jpg", 10, [], "deezer", "202", TracksLoaded: false)
        ];

        var stored = YouTubeProvider.RebindSearchAlbumsStreamUrls(input, string.Empty);
        var hostA = YouTubeProvider.RebindSearchAlbumsStreamUrls(stored, "http://host-a");
        var hostB = YouTubeProvider.RebindSearchAlbumsStreamUrls(stored, "https://host-b/");

        Assert.Equal(string.Empty, stored[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, stored[0].Tracks[1].StreamUrl);

        Assert.Equal("http://host-a/api/catalog/stream/srh0000001A", hostA[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostA[0].Tracks[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/srh0000001A", hostB[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostB[0].Tracks[1].StreamUrl);

        Assert.Equal("sa-1", hostA[0].Id);
        Assert.Equal("Parachutes", hostA[0].Title);
        Assert.Equal("Coldplay", hostA[0].Artist);
        Assert.Equal("https://img/p.jpg", hostA[0].ArtworkUrl);
        Assert.Equal(10, hostA[0].TrackCount);
        Assert.Equal("deezer", hostA[0].SourceProvider);
        Assert.Equal("200", hostA[0].SourceAlbumId);
        Assert.True(hostA[0].TracksLoaded);
        Assert.Equal(5, hostA[0].Tracks[0].TrackNumber);
        Assert.Empty(hostA[1].Tracks);

        Assert.Equal("https://stale/api/catalog/stream/srh0000001A", input[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, stored[0].Tracks[0].StreamUrl);
    }

    [Fact]
    public void RebindSearchAlbumsStreamUrls_PreservesEmptyCollections()
    {
        IReadOnlyList<RecommendedAlbumResponse> empty = [];
        Assert.Same(empty, YouTubeProvider.RebindSearchAlbumsStreamUrls(empty, "https://host-a"));

        IReadOnlyList<RecommendedAlbumResponse> withoutTracks =
        [
            new("sa-1", "Parachutes", "Coldplay", "https://img/p.jpg", 10, [], "deezer", "200", TracksLoaded: false)
        ];
        Assert.Same(withoutTracks, YouTubeProvider.RebindSearchAlbumsStreamUrls(withoutTracks, "https://host-a"));
    }

    [Fact]
    public async Task SearchAlbumMetadataAsync_CacheHitAcrossDifferentHosts_SharesSingleFetch()
    {
        var deezerCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((request, _) =>
        {
            var isDeezer = request.RequestUri?.Host.Contains("deezer", StringComparison.OrdinalIgnoreCase) == true;
            if (isDeezer)
                Interlocked.Increment(ref deezerCalls);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isDeezer ? DeezerAlbumSearchJson : "{}", Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var fromHostA = await provider.SearchAlbumMetadataAsync("Coldplay", "http://host-a", limit: 12);
        var fromHostB = await provider.SearchAlbumMetadataAsync("  coldplay  ", "https://host-b", limit: 12);

        Assert.Equal(1, deezerCalls);
        Assert.Equal(new[] { "Parachutes", "A Rush of Blood to the Head" }, fromHostA.Select(a => a.Title));
        Assert.Equal(new[] { "Parachutes", "A Rush of Blood to the Head" }, fromHostB.Select(a => a.Title));
        Assert.True(cache.TryGetValue(YouTubeProvider.BuildSearchAlbumsCacheKey("Coldplay", 12), out IReadOnlyList<RecommendedAlbumResponse>? _));
    }

    [Fact]
    public async Task SearchAlbumMetadataAsync_CacheHitWithNestedTracks_RebindsPerHostWithoutMutatingCache()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(DeezerAlbumSearchJson, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var key = YouTubeProvider.BuildSearchAlbumsCacheKey("Coldplay", 12);
        IReadOnlyList<RecommendedAlbumResponse> cached =
        [
            new(
                "sa-1",
                "Parachutes",
                "Coldplay",
                "https://img/p.jpg",
                2,
                [
                    new YouTubeCatalogTrack("youtube", "srh0000001A", "Yellow", "Coldplay", "Parachutes", 269, "https://img/y.jpg", string.Empty),
                    new YouTubeCatalogTrack("deezer", "777777", "Shiver", "Coldplay", "Parachutes", 299, "https://img/s.jpg", string.Empty)
                ],
                "deezer",
                "200",
                TracksLoaded: true)
        ];
        cache.Set(key, cached, TimeSpan.FromMinutes(15));

        var hostA = await provider.SearchAlbumMetadataAsync("Coldplay", "http://host-a", limit: 12);
        var hostB = await provider.SearchAlbumMetadataAsync("Coldplay", "https://host-b", limit: 12);

        Assert.Equal(0, httpCalls);
        Assert.Equal("http://host-a/api/catalog/stream/srh0000001A", hostA[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostA[0].Tracks[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/srh0000001A", hostB[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostB[0].Tracks[1].StreamUrl);
        Assert.Equal(string.Empty, cached[0].Tracks[0].StreamUrl);
    }

    [Fact]
    public async Task SearchAlbumMetadataAsync_ConcurrentCallersWithDifferentHosts_ShareSingleFlight()
    {
        var deezerCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (request, ct) =>
        {
            var isDeezer = request.RequestUri?.Host.Contains("deezer", StringComparison.OrdinalIgnoreCase) == true;
            if (isDeezer)
            {
                Interlocked.Increment(ref deezerCalls);
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isDeezer ? DeezerAlbumSearchJson : "{}", Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var callA = provider.SearchAlbumMetadataAsync("Coldplay", "http://host-a", limit: 12);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.SearchAlbumMetadataAsync("Coldplay", "https://host-b", limit: 12);

        releaseFirstRequest.TrySetResult();
        var results = await Task.WhenAll(callA, callB);

        Assert.Equal(1, deezerCalls);
        Assert.Equal(new[] { "Parachutes", "A Rush of Blood to the Head" }, results[0].Select(a => a.Title));
        Assert.Equal(new[] { "Parachutes", "A Rush of Blood to the Head" }, results[1].Select(a => a.Title));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
