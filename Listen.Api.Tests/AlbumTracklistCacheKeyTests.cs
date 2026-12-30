using System.Net;
using System.Text;
using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class AlbumTracklistCacheKeyTests
{
    private const string DeezerAlbumWithTracksJson = """
        {
          "id": 100,
          "title": "In Rainbows",
          "nb_tracks": 1,
          "cover_xl": "https://img/ir.jpg",
          "tracks": {
            "data": [
              { "id": 5001, "title": "15 Step", "duration": 237, "track_position": 1, "artist": { "name": "Radiohead" } }
            ]
          }
        }
        """;

    private const string DeezerEmptyAlbumJson = """
        {
          "id": 101,
          "title": "Empty Album",
          "nb_tracks": 0,
          "tracks": { "data": [] }
        }
        """;

    private const string EmptyDeezerListJson = """{ "data": [] }""";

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
    public void BuildAlbumTracklistCacheKey_UsesV3ExcludesBaseUrlAndIsolatesProviderAndId()
    {
        var key = YouTubeProvider.BuildAlbumTracklistCacheKey("deezer", "100");

        Assert.Equal("yt:album-tracklist:v3:deezer:100", key);
        Assert.DoesNotContain("http", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(key, YouTubeProvider.BuildAlbumTracklistCacheKey("  DEEZER ", " 100 "));
        Assert.NotEqual(key, YouTubeProvider.BuildAlbumTracklistCacheKey("youtube-playlist", "100"));
        Assert.NotEqual(key, YouTubeProvider.BuildAlbumTracklistCacheKey("deezer", "200"));
    }

    [Fact]
    public void RebindAlbumTracklistStreamUrls_RebindsYouTubePreservesNonYouTubeMetadataAndImmutability()
    {
        var input = new AlbumTracklistResponse(
            "loaded",
            2,
            [
                new YouTubeCatalogTrack("youtube", "trk0000001A", "15 Step", "Radiohead", "In Rainbows", 237, "https://img/ir.jpg", "https://stale/1", TrackNumber: 1),
                new YouTubeCatalogTrack("deezer", "5001", "Bodysnatchers", "Radiohead", "In Rainbows", 242, "https://img/ir.jpg", "https://stale/2", TrackNumber: 2)
            ]);

        var stored = YouTubeProvider.RebindAlbumTracklistStreamUrls(input, string.Empty);
        var hostA = YouTubeProvider.RebindAlbumTracklistStreamUrls(stored, "http://host-a");
        var hostB = YouTubeProvider.RebindAlbumTracklistStreamUrls(stored, "https://host-b/");

        Assert.All(stored.Tracks, t => Assert.Equal(string.Empty, t.StreamUrl));
        Assert.Equal("http://host-a/api/catalog/stream/trk0000001A", hostA.Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostA.Tracks[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/trk0000001A", hostB.Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostB.Tracks[1].StreamUrl);

        Assert.Equal("loaded", hostA.Status);
        Assert.Equal(2, hostA.ExpectedTracks);
        Assert.Equal("15 Step", hostA.Tracks[0].Title);
        Assert.Equal(1, hostA.Tracks[0].TrackNumber);
        Assert.Equal("https://stale/1", input.Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, stored.Tracks[0].StreamUrl);
    }

    [Fact]
    public void RebindAlbumTracklistStreamUrls_PreservesEmptyTracklist()
    {
        var empty = new AlbumTracklistResponse("empty", 0, []);
        Assert.Same(empty, YouTubeProvider.RebindAlbumTracklistStreamUrls(empty, "https://host-a"));
    }

    [Fact]
    public async Task GetAlbumTracksAsync_CacheHitAcrossDifferentHosts_RebindsWithoutMutatingCache()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(EmptyDeezerListJson, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var key = YouTubeProvider.BuildAlbumTracklistCacheKey("deezer", "100");
        var cached = new AlbumTracklistResponse(
            "loaded",
            2,
            [
                new YouTubeCatalogTrack("youtube", "trk0000001A", "15 Step", "Radiohead", "In Rainbows", 237, "https://img/ir.jpg", string.Empty),
                new YouTubeCatalogTrack("deezer", "5001", "Bodysnatchers", "Radiohead", "In Rainbows", 242, "https://img/ir.jpg", string.Empty)
            ]);
        cache.Set(key, cached, TimeSpan.FromHours(6));

        var hostA = await provider.GetAlbumTracksAsync("deezer", "100", "Radiohead", "In Rainbows", "http://host-a");
        var hostB = await provider.GetAlbumTracksAsync("DEEZER", "100", "Radiohead", "In Rainbows", "https://host-b");

        Assert.Equal(0, httpCalls);
        Assert.Equal("http://host-a/api/catalog/stream/trk0000001A", hostA.Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostA.Tracks[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/trk0000001A", hostB.Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostB.Tracks[1].StreamUrl);
        Assert.Equal(string.Empty, cached.Tracks[0].StreamUrl);
    }

    [Fact]
    public async Task GetAlbumTracksAsync_CacheMissWithEmptyAlbum_CachesUnderV3AndReusesAcrossHosts()
    {
        var albumCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Equals("/album/101", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref albumCalls);

            var body = path.Equals("/album/101", StringComparison.OrdinalIgnoreCase)
                ? DeezerEmptyAlbumJson
                : EmptyDeezerListJson;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var first = await provider.GetAlbumTracksAsync("deezer", "101", "Radiohead", "Empty Album", "http://host-a");
        var second = await provider.GetAlbumTracksAsync("deezer", "101", "Radiohead", "Empty Album", "https://host-b");

        Assert.Equal("empty", first.Status);
        Assert.Equal("empty", second.Status);
        Assert.Empty(first.Tracks);
        Assert.Empty(second.Tracks);
        Assert.Equal(1, albumCalls);
        Assert.True(cache.TryGetValue(YouTubeProvider.BuildAlbumTracklistCacheKey("deezer", "101"), out AlbumTracklistResponse? stored));
        Assert.NotNull(stored);
        Assert.Equal("empty", stored!.Status);
    }

    [Fact]
    public async Task GetAlbumTracksAsync_ConcurrentCallersWithDifferentHosts_ShareSingleFlightAndKeepDeezerStreamEmpty()
    {
        var albumCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            string body;
            if (uri.Host.Contains("deezer", StringComparison.OrdinalIgnoreCase))
            {
                if (uri.AbsolutePath.Equals("/album/100", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref albumCalls);
                    firstRequestStarted.TrySetResult();
                    await releaseFirstRequest.Task.WaitAsync(ct);
                    body = DeezerAlbumWithTracksJson;
                }
                else
                {
                    body = EmptyDeezerListJson;
                }
            }
            else
            {
                body = EmptyYouTubeSearchJson;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var callA = provider.GetAlbumTracksAsync("deezer", "100", "Radiohead", "In Rainbows", "http://host-a");
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.GetAlbumTracksAsync("deezer", "100", "Radiohead", "In Rainbows", "https://host-b");

        releaseFirstRequest.TrySetResult();
        var results = await Task.WhenAll(callA, callB);

        Assert.Equal(1, albumCalls);
        Assert.All(results, r =>
        {
            Assert.Single(r.Tracks);
            Assert.Equal("deezer", r.Tracks[0].Provider);
            Assert.Equal(string.Empty, r.Tracks[0].StreamUrl);
        });
    }

    [Fact]
    public async Task GetAlbumTracksAsync_CancellingOneCaller_DoesNotCancelSecondCaller()
    {
        var albumCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (request, ct) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Equals("/album/101", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref albumCalls);
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct);
            }

            var body = path.Equals("/album/101", StringComparison.OrdinalIgnoreCase)
                ? DeezerEmptyAlbumJson
                : EmptyDeezerListJson;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);
        using var ctsA = new CancellationTokenSource();

        var callA = provider.GetAlbumTracksAsync("deezer", "101", "Radiohead", "Empty Album", "http://host-a", ctsA.Token);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.GetAlbumTracksAsync("deezer", "101", "Radiohead", "Empty Album", "https://host-b");

        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await callA);

        releaseFirstRequest.TrySetResult();
        var resultB = await callB;

        Assert.Equal("empty", resultB.Status);
        Assert.Equal(1, albumCalls);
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
