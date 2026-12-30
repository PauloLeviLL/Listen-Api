using System.Net;
using System.Text;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class YouTubeAlbumsCacheKeyTests
{
    private const string EmptyYouTubeSearchJson = """
        {
          "contents": {
            "twoColumnSearchResultsRenderer": {
              "primaryContents": {
                "sectionListRenderer": {
                  "contents": []
                }
              }
            }
          }
        }
        """;

    [Fact]
    public void BuildAlbumsCacheKey_UsesV36ExcludesBaseUrlAndIsolatesAllParameters()
    {
        var key = YouTubeProvider.BuildAlbumsCacheKey("Coldplay Parachutes", "Coldplay", 24, 50);

        Assert.StartsWith("yt:albums:v36:", key, StringComparison.Ordinal);
        Assert.DoesNotContain("http", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(YouTubeProvider.BuildAlbumsCacheKey("  coldplay parachutes ", "  COLDPLAY  ", 24, 50), key);
        Assert.NotEqual(key, YouTubeProvider.BuildAlbumsCacheKey("Coldplay Rush", "Coldplay", 24, 50));
        Assert.NotEqual(key, YouTubeProvider.BuildAlbumsCacheKey("Coldplay Parachutes", "Radiohead", 24, 50));
        Assert.NotEqual(key, YouTubeProvider.BuildAlbumsCacheKey("Coldplay Parachutes", "Coldplay", 12, 50));
        Assert.NotEqual(key, YouTubeProvider.BuildAlbumsCacheKey("Coldplay Parachutes", "Coldplay", 24, 20));
    }

    [Fact]
    public void RebindAlbumsStreamUrls_RebindsAllNestedTracksPreservesMetadataAndImmutability()
    {
        var yt1 = new YouTubeCatalogTrack("youtube", "alb0000001A", "Don't Panic", "Coldplay", "Parachutes", 137, "https://img/1.jpg", "https://stale/1", TrackNumber: 1);
        var yt2 = new YouTubeCatalogTrack("youtube", "alb0000002A", "Yellow", "Coldplay", "Parachutes", 269, "https://img/2.jpg", "https://stale/2", TrackNumber: 5);
        var dz1 = new YouTubeCatalogTrack("deezer", "123456", "Meta Only", "Coldplay", "Parachutes", 180, "https://img/3.jpg", "https://stale/3", TrackNumber: 6);
        var yt3 = new YouTubeCatalogTrack("youtube", "alb0000003A", "Politik", "Coldplay", "AROBTTH", 318, "https://img/4.jpg", "https://stale/4", TrackNumber: 1);

        IReadOnlyList<YouTubeAlbumSearchResult> input =
        [
            new("Parachutes", "Coldplay", "https://img/p.jpg", [yt1, yt2, dz1], "youtube-playlist", "PL1"),
            new("A Rush of Blood to the Head", "Coldplay", "https://img/a.jpg", [yt3], "youtube-playlist", "PL2"),
            new("Empty Album", "Coldplay", "https://img/e.jpg", [], "youtube-playlist", "PL3")
        ];

        var stored = YouTubeProvider.RebindAlbumsStreamUrls(input, string.Empty);
        var hostA = YouTubeProvider.RebindAlbumsStreamUrls(stored, "http://host-a");
        var hostB = YouTubeProvider.RebindAlbumsStreamUrls(stored, "https://host-b/");

        Assert.All(stored.SelectMany(a => a.Tracks), t => Assert.Equal(string.Empty, t.StreamUrl));

        Assert.Equal("http://host-a/api/catalog/stream/alb0000001A", hostA[0].Tracks[0].StreamUrl);
        Assert.Equal("http://host-a/api/catalog/stream/alb0000002A", hostA[0].Tracks[1].StreamUrl);
        Assert.Equal(string.Empty, hostA[0].Tracks[2].StreamUrl);
        Assert.Equal("http://host-a/api/catalog/stream/alb0000003A", hostA[1].Tracks[0].StreamUrl);
        Assert.Empty(hostA[2].Tracks);

        Assert.Equal("https://host-b/api/catalog/stream/alb0000001A", hostB[0].Tracks[0].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/alb0000002A", hostB[0].Tracks[1].StreamUrl);
        Assert.Equal(string.Empty, hostB[0].Tracks[2].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/alb0000003A", hostB[1].Tracks[0].StreamUrl);

        // Metadata preserved.
        Assert.Equal("Parachutes", hostA[0].AlbumTitle);
        Assert.Equal("Coldplay", hostA[0].Artist);
        Assert.Equal("https://img/p.jpg", hostA[0].ArtworkUrl);
        Assert.Equal("youtube-playlist", hostA[0].SourceProvider);
        Assert.Equal("PL1", hostA[0].SourceAlbumId);
        Assert.Equal(5, hostA[0].Tracks[1].TrackNumber);

        // Immutability check.
        Assert.Equal("https://stale/1", input[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, stored[0].Tracks[0].StreamUrl);
    }

    [Fact]
    public void RebindAlbumsStreamUrls_PreservesEmptyCollectionsAndAlbumsWithoutTracks()
    {
        IReadOnlyList<YouTubeAlbumSearchResult> empty = [];
        Assert.Same(empty, YouTubeProvider.RebindAlbumsStreamUrls(empty, "https://host-a"));

        IReadOnlyList<YouTubeAlbumSearchResult> noTracks =
        [
            new("Empty", "Artist", "https://img/e.jpg", [], "youtube-playlist", "PL0")
        ];
        Assert.Same(noTracks, YouTubeProvider.RebindAlbumsStreamUrls(noTracks, "https://host-a"));
    }

    [Fact]
    public async Task SearchAlbumsAsync_CacheHitAcrossDifferentHosts_RebindsPerHostWithoutMutatingCache()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(EmptyYouTubeSearchJson, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var key = YouTubeProvider.BuildAlbumsCacheKey("Coldplay Parachutes", null, 12, 25);
        IReadOnlyList<YouTubeAlbumSearchResult> cached =
        [
            new(
                "Parachutes",
                "Coldplay",
                "https://img/p.jpg",
                [
                    new YouTubeCatalogTrack("youtube", "alb0000001A", "Yellow", "Coldplay", "Parachutes", 269, "https://img/y.jpg", string.Empty),
                    new YouTubeCatalogTrack("deezer", "123456", "Meta", "Coldplay", "Parachutes", 180, "https://img/d.jpg", string.Empty)
                ],
                "youtube-playlist",
                "PL1")
        ];
        cache.Set(key, cached, TimeSpan.FromMinutes(25));

        var hostA = await provider.SearchAlbumsAsync("Coldplay Parachutes", null, "http://host-a", limit: 12, maxTracksPerAlbum: 25);
        var hostB = await provider.SearchAlbumsAsync("  coldplay parachutes ", null, "https://host-b", limit: 12, maxTracksPerAlbum: 25);

        Assert.Equal(0, httpCalls);
        Assert.Equal("http://host-a/api/catalog/stream/alb0000001A", hostA[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostA[0].Tracks[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/alb0000001A", hostB[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostB[0].Tracks[1].StreamUrl);
        Assert.Equal(string.Empty, cached[0].Tracks[0].StreamUrl);
    }

    [Fact]
    public async Task SearchAlbumsAsync_CacheMissStoresOriginIndependentEntryAndReusesAcrossHosts()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(EmptyYouTubeSearchJson, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var first = await provider.SearchAlbumsAsync("Unknown Album Query", null, "http://host-a", limit: 8, maxTracksPerAlbum: 15);
        var callsAfterMiss = httpCalls;
        var second = await provider.SearchAlbumsAsync("Unknown Album Query", null, "https://host-b", limit: 8, maxTracksPerAlbum: 15);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.True(callsAfterMiss > 0);
        Assert.Equal(callsAfterMiss, httpCalls);
        var key = YouTubeProvider.BuildAlbumsCacheKey("Unknown Album Query", null, 8, 15);
        Assert.True(cache.TryGetValue(key, out IReadOnlyList<YouTubeAlbumSearchResult>? _));
    }

    [Fact]
    public async Task SearchAlbumsAsync_ConcurrentCallersWithDifferentHosts_ShareSingleFlight()
    {
        var httpCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref httpCalls) == 1)
            {
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(EmptyYouTubeSearchJson, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var callA = provider.SearchAlbumsAsync("Concurrent Album", null, "http://host-a", limit: 8, maxTracksPerAlbum: 10);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.SearchAlbumsAsync("Concurrent Album", null, "https://host-b", limit: 8, maxTracksPerAlbum: 10);

        releaseFirstRequest.TrySetResult();
        var results = await Task.WhenAll(callA, callB);

        Assert.Equal(1, httpCalls);
        Assert.Empty(results[0]);
        Assert.Empty(results[1]);
    }

    [Fact]
    public async Task SearchAlbumsAsync_CancellingOneCaller_DoesNotCancelSecondCaller()
    {
        var httpCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref httpCalls) == 1)
            {
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(EmptyYouTubeSearchJson, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);
        using var ctsA = new CancellationTokenSource();

        var callA = provider.SearchAlbumsAsync("Cancel Test Album", null, "http://host-a", limit: 8, maxTracksPerAlbum: 10, ctsA.Token);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.SearchAlbumsAsync("Cancel Test Album", null, "https://host-b", limit: 8, maxTracksPerAlbum: 10);

        // Give caller B a moment to register on the shared flight before cancelling A.
        await Task.Delay(50);
        ctsA.Cancel();
        releaseFirstRequest.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await callA);
        var resultB = await callB;

        Assert.Empty(resultB);
        Assert.Equal(1, httpCalls);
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
