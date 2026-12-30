using System.Net;
using System.Text;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class DeezerAlbumTracksCacheKeyTests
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

    private const string EmptyDeezerTracksJson = """{ "data": [] }""";

    private static readonly YouTubeProvider.OfficialArtistChannels EmptyChannels = new(null, null, null);

    [Fact]
    public void BuildDeezerAlbumTracksCacheKey_UsesV3ExcludesBaseUrlAndIsolatesAlbumAndArtist()
    {
        var key = YouTubeProvider.BuildDeezerAlbumTracksCacheKey(42, "Radiohead");

        Assert.StartsWith("yt:dz-album-tracks:v3:42:", key, StringComparison.Ordinal);
        Assert.DoesNotContain("http", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(YouTubeProvider.BuildDeezerAlbumTracksCacheKey(42, "  radiohead  "), key);
        Assert.NotEqual(key, YouTubeProvider.BuildDeezerAlbumTracksCacheKey(99, "Radiohead"));
        Assert.NotEqual(key, YouTubeProvider.BuildDeezerAlbumTracksCacheKey(42, "Nirvana"));
    }

    [Fact]
    public void RebindDeezerAlbumTracksStreamUrls_RebindsYouTubePreservesNonYouTubeMetadataAndImmutability()
    {
        IReadOnlyList<YouTubeCatalogTrack> input =
        [
            new("youtube", "dzt0000001A", "15 Step", "Radiohead", "In Rainbows", 237, "https://img/ir.jpg", "https://stale/1", TrackNumber: 1),
            new("deezer", "123456", "Meta Only", "Radiohead", "In Rainbows", 180, "https://img/ir.jpg", "https://stale/2", TrackNumber: 2)
        ];

        var stored = YouTubeProvider.RebindDeezerAlbumTracksStreamUrls(input, string.Empty);
        var hostA = YouTubeProvider.RebindDeezerAlbumTracksStreamUrls(stored, "http://host-a");
        var hostB = YouTubeProvider.RebindDeezerAlbumTracksStreamUrls(stored, "https://host-b/");

        Assert.All(stored, t => Assert.Equal(string.Empty, t.StreamUrl));
        Assert.Equal("http://host-a/api/catalog/stream/dzt0000001A", hostA[0].StreamUrl);
        Assert.Equal(string.Empty, hostA[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/dzt0000001A", hostB[0].StreamUrl);
        Assert.Equal(string.Empty, hostB[1].StreamUrl);

        Assert.Equal("15 Step", hostA[0].Title);
        Assert.Equal("Radiohead", hostA[0].Artist);
        Assert.Equal("In Rainbows", hostA[0].Album);
        Assert.Equal(237, hostA[0].DurationSeconds);
        Assert.Equal("https://img/ir.jpg", hostA[0].ArtworkUrl);
        Assert.Equal(1, hostA[0].TrackNumber);

        Assert.Equal("https://stale/1", input[0].StreamUrl);
        Assert.Equal(string.Empty, stored[0].StreamUrl);
    }

    [Fact]
    public void RebindDeezerAlbumTracksStreamUrls_PreservesEmptyCollection()
    {
        IReadOnlyList<YouTubeCatalogTrack> empty = [];
        Assert.Same(empty, YouTubeProvider.RebindDeezerAlbumTracksStreamUrls(empty, "https://host-a"));
    }

    [Fact]
    public async Task FetchAlbumTracksFromDeezerAndYouTubeAsync_CacheHitAcrossDifferentHosts_RebindsWithoutMutatingCache()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(EmptyDeezerTracksJson, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var album = new YouTubeProvider.DeezerAlbumInfo(42, "In Rainbows", "https://img/ir.jpg", "album", "2007-10-10", 10);
        var key = YouTubeProvider.BuildDeezerAlbumTracksCacheKey(album.Id, "Radiohead");
        IReadOnlyList<YouTubeCatalogTrack> cached =
        [
            new("youtube", "dzt0000001A", "15 Step", "Radiohead", "In Rainbows", 237, "https://img/ir.jpg", string.Empty),
            new("deezer", "123456", "Meta Only", "Radiohead", "In Rainbows", 180, "https://img/ir.jpg", string.Empty)
        ];
        cache.Set(key, cached, TimeSpan.FromHours(6));

        var hostA = await provider.FetchAlbumTracksFromDeezerAndYouTubeAsync(album, "Radiohead", EmptyChannels, "http://host-a", 20, CancellationToken.None);
        var hostB = await provider.FetchAlbumTracksFromDeezerAndYouTubeAsync(album, "  radiohead ", EmptyChannels, "https://host-b", 20, CancellationToken.None);

        Assert.Equal(0, httpCalls);
        Assert.Equal("http://host-a/api/catalog/stream/dzt0000001A", hostA[0].StreamUrl);
        Assert.Equal(string.Empty, hostA[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/dzt0000001A", hostB[0].StreamUrl);
        Assert.Equal(string.Empty, hostB[1].StreamUrl);
        Assert.Equal(string.Empty, cached[0].StreamUrl);
    }

    [Fact]
    public async Task FetchAlbumTracksFromDeezerAndYouTubeAsync_CacheMissWithEmptyResult_DoesNotCacheEmptyList()
    {
        var deezerCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((request, _) =>
        {
            var isDeezer = request.RequestUri?.Host.Contains("deezer", StringComparison.OrdinalIgnoreCase) == true;
            if (isDeezer)
                Interlocked.Increment(ref deezerCalls);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isDeezer ? EmptyDeezerTracksJson : EmptyYouTubeSearchJson, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var album = new YouTubeProvider.DeezerAlbumInfo(77, "Missing Tracks", "https://img/m.jpg", "album", "2020-01-01", 0);
        var result = await provider.FetchAlbumTracksFromDeezerAndYouTubeAsync(album, "Unknown Artist", EmptyChannels, "http://host-a", 20, CancellationToken.None);

        Assert.Empty(result);
        Assert.Equal(1, deezerCalls);
        var key = YouTubeProvider.BuildDeezerAlbumTracksCacheKey(album.Id, "Unknown Artist");
        Assert.False(cache.TryGetValue(key, out _));
    }

    [Fact]
    public async Task FetchAlbumTracksFromDeezerAndYouTubeAsync_ConcurrentCallersWithDifferentHosts_ShareSingleFlight()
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
                Content = new StringContent(isDeezer ? EmptyDeezerTracksJson : EmptyYouTubeSearchJson, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);
        var album = new YouTubeProvider.DeezerAlbumInfo(88, "Concurrent Album", "https://img/c.jpg", "album", "2021-01-01", 5);

        var callA = provider.FetchAlbumTracksFromDeezerAndYouTubeAsync(album, "Radiohead", EmptyChannels, "http://host-a", 20, CancellationToken.None);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.FetchAlbumTracksFromDeezerAndYouTubeAsync(album, "Radiohead", EmptyChannels, "https://host-b", 20, CancellationToken.None);

        releaseFirstRequest.TrySetResult();
        var results = await Task.WhenAll(callA, callB);

        Assert.Equal(1, deezerCalls);
        Assert.Empty(results[0]);
        Assert.Empty(results[1]);
    }

    [Fact]
    public async Task FetchAlbumTracksFromDeezerAndYouTubeAsync_CancellingOneCaller_DoesNotCancelSecondCaller()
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
                Content = new StringContent(isDeezer ? EmptyDeezerTracksJson : EmptyYouTubeSearchJson, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);
        using var ctsA = new CancellationTokenSource();
        var album = new YouTubeProvider.DeezerAlbumInfo(89, "Cancel Album", "https://img/x.jpg", "album", "2022-01-01", 5);

        var callA = provider.FetchAlbumTracksFromDeezerAndYouTubeAsync(album, "Radiohead", EmptyChannels, "http://host-a", 20, ctsA.Token);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.FetchAlbumTracksFromDeezerAndYouTubeAsync(album, "Radiohead", EmptyChannels, "https://host-b", 20, CancellationToken.None);

        await Task.Delay(50);
        ctsA.Cancel();
        releaseFirstRequest.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await callA);
        var resultB = await callB;

        Assert.Empty(resultB);
        Assert.Equal(1, deezerCalls);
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
