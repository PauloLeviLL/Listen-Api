using System.Net;
using System.Text;
using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class ArtistAlbumsCacheKeyTests
{
    private const string ArtistSearchJson = """
        {
          "data": [
            { "id": 42, "name": "Radiohead" }
          ]
        }
        """;

    private const string ArtistAlbumsJson = """
        {
          "data": [
            { "id": 100, "title": "In Rainbows", "record_type": "album", "release_date": "2007-10-10", "nb_tracks": 10, "cover_xl": "https://img/ir.jpg" },
            { "id": 101, "title": "OK Computer", "record_type": "album", "release_date": "1997-05-21", "nb_tracks": 12, "cover_xl": "https://img/ok.jpg" }
          ]
        }
        """;

    [Fact]
    public void BuildArtistAlbumsCacheKey_UsesV3AndExcludesBaseUrl()
    {
        var key = YouTubeProvider.BuildArtistAlbumsCacheKey("Radiohead");
        Assert.StartsWith("yt:artist-albums:v3:", key, StringComparison.Ordinal);
        Assert.DoesNotContain("http", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(YouTubeProvider.BuildArtistAlbumsCacheKey("  radiohead "), key);
        Assert.NotEqual(key, YouTubeProvider.BuildArtistAlbumsCacheKey("Nirvana"));
    }

    [Fact]
    public void RebindArtistAlbumsStreamUrls_RebindsNestedTracksWithoutMutatingInput()
    {
        var ytTrack = new YouTubeCatalogTrack("youtube", "alb0000001A", "15 Step", "Radiohead", "In Rainbows", 237, "https://img/t1.jpg", "https://stale-host/api/catalog/stream/alb0000001A", TrackNumber: 1);
        var deezerTrack = new YouTubeCatalogTrack("deezer", "123456", "Nude", "Radiohead", "In Rainbows", 255, "https://img/t2.jpg", "https://stale-host/api/catalog/stream/123456", TrackNumber: 3);

        var albums = new List<RecommendedAlbumResponse>
        {
            new("al-1", "In Rainbows", "Radiohead", "https://img/ir.jpg", 10, [ytTrack, deezerTrack], "deezer", "100", TracksLoaded: true),
            new("al-2", "OK Computer", "Radiohead", "https://img/ok.jpg", 12, [], "deezer", "101", TracksLoaded: false)
        };

        var stored = YouTubeProvider.RebindArtistAlbumsStreamUrls(albums, string.Empty);
        var reboundA = YouTubeProvider.RebindArtistAlbumsStreamUrls(stored, "http://host-a");
        var reboundB = YouTubeProvider.RebindArtistAlbumsStreamUrls(stored, "https://host-b/");

        Assert.Equal(string.Empty, stored[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, stored[0].Tracks[1].StreamUrl);

        Assert.Equal("http://host-a/api/catalog/stream/alb0000001A", reboundA[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, reboundA[0].Tracks[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/alb0000001A", reboundB[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, reboundB[0].Tracks[1].StreamUrl);

        // Metadata and unrelated fields preserved.
        Assert.Equal("al-1", reboundA[0].Id);
        Assert.Equal("In Rainbows", reboundA[0].Title);
        Assert.Equal("Radiohead", reboundA[0].Artist);
        Assert.Equal("https://img/ir.jpg", reboundA[0].ArtworkUrl);
        Assert.Equal(10, reboundA[0].TrackCount);
        Assert.Equal("deezer", reboundA[0].SourceProvider);
        Assert.Equal("100", reboundA[0].SourceAlbumId);
        Assert.True(reboundA[0].TracksLoaded);
        Assert.Equal(1, reboundA[0].Tracks[0].TrackNumber);
        Assert.Empty(reboundA[1].Tracks);
        Assert.False(reboundA[1].TracksLoaded);

        // Original input and stored copy remain untouched.
        Assert.Equal("https://stale-host/api/catalog/stream/alb0000001A", albums[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, stored[0].Tracks[0].StreamUrl);
    }

    [Fact]
    public void RebindArtistAlbumsStreamUrls_PreservesEmptyCollections()
    {
        IReadOnlyList<RecommendedAlbumResponse> empty = [];
        Assert.Same(empty, YouTubeProvider.RebindArtistAlbumsStreamUrls(empty, "https://host-a"));

        IReadOnlyList<RecommendedAlbumResponse> withoutTracks =
        [
            new("al-1", "In Rainbows", "Radiohead", "https://img/ir.jpg", 10, [], "deezer", "100", TracksLoaded: false)
        ];
        Assert.Same(withoutTracks, YouTubeProvider.RebindArtistAlbumsStreamUrls(withoutTracks, "https://host-a"));
    }

    [Fact]
    public async Task GetArtistAlbumsAsync_CacheHitAcrossDifferentHosts_SharesSingleFetch()
    {
        var artistSearchCalls = 0;
        var artistAlbumsCalls = 0;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            string body;
            if (url.Contains("/search/artist", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref artistSearchCalls);
                body = ArtistSearchJson;
            }
            else
            {
                Interlocked.Increment(ref artistAlbumsCalls);
                body = ArtistAlbumsJson;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var fromHostA = await provider.GetArtistAlbumsAsync("Radiohead", "http://host-a");
        var fromHostB = await provider.GetArtistAlbumsAsync("  radiohead  ", "https://host-b");

        Assert.Equal(1, artistSearchCalls);
        Assert.Equal(1, artistAlbumsCalls);
        Assert.Equal(new[] { "In Rainbows", "OK Computer" }, fromHostA.Select(a => a.Title));
        Assert.Equal(new[] { "In Rainbows", "OK Computer" }, fromHostB.Select(a => a.Title));
        Assert.True(cache.TryGetValue(YouTubeProvider.BuildArtistAlbumsCacheKey("Radiohead"), out IReadOnlyList<RecommendedAlbumResponse>? _));
    }

    [Fact]
    public async Task GetArtistAlbumsAsync_CacheHitWithNestedTracks_RebindsPerHostWithoutMutatingCache()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ArtistAlbumsJson, Encoding.UTF8, "application/json")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var key = YouTubeProvider.BuildArtistAlbumsCacheKey("Radiohead");
        IReadOnlyList<RecommendedAlbumResponse> cached =
        [
            new(
                "al-1",
                "In Rainbows",
                "Radiohead",
                "https://img/ir.jpg",
                2,
                [
                    new YouTubeCatalogTrack("youtube", "alb0000001A", "15 Step", "Radiohead", "In Rainbows", 237, "https://img/t1.jpg", string.Empty),
                    new YouTubeCatalogTrack("deezer", "99999", "Meta", "Radiohead", "In Rainbows", 180, "https://img/t2.jpg", string.Empty)
                ],
                "deezer",
                "100",
                TracksLoaded: true)
        ];
        cache.Set(key, cached, TimeSpan.FromMinutes(25));

        var hostA = await provider.GetArtistAlbumsAsync("Radiohead", "http://host-a");
        var hostB = await provider.GetArtistAlbumsAsync("Radiohead", "https://host-b");

        Assert.Equal(0, httpCalls);
        Assert.Equal("http://host-a/api/catalog/stream/alb0000001A", hostA[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostA[0].Tracks[1].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/alb0000001A", hostB[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, hostB[0].Tracks[1].StreamUrl);
        Assert.Equal(string.Empty, cached[0].Tracks[0].StreamUrl);
    }

    [Fact]
    public async Task GetArtistAlbumsAsync_ConcurrentCallersWithDifferentHosts_ShareSingleFlight()
    {
        var artistSearchCalls = 0;
        var artistAlbumsCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (request, ct) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            string body;
            if (url.Contains("/search/artist", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref artistSearchCalls);
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct);
                body = ArtistSearchJson;
            }
            else
            {
                Interlocked.Increment(ref artistAlbumsCalls);
                body = ArtistAlbumsJson;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var callA = provider.GetArtistAlbumsAsync("Radiohead", "http://host-a");
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.GetArtistAlbumsAsync("Radiohead", "https://host-b");

        releaseFirstRequest.TrySetResult();
        var results = await Task.WhenAll(callA, callB);

        Assert.Equal(1, artistSearchCalls);
        Assert.Equal(1, artistAlbumsCalls);
        Assert.Equal(new[] { "In Rainbows", "OK Computer" }, results[0].Select(a => a.Title));
        Assert.Equal(new[] { "In Rainbows", "OK Computer" }, results[1].Select(a => a.Title));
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
