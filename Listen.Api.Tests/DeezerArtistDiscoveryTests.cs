using System.Net;
using System.Text;
using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class DeezerArtistDiscoveryTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request, cancellationToken));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task DeezerArtistSearch_FindsArtistWithoutAnyTracks()
    {
        const string deezerJson = """
            {
              "data": [
                {
                  "id": 12345,
                  "name": "Daft Punk",
                  "picture_xl": "https://img.test/daft-punk-xl.jpg"
                }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deezerJson, Encoding.UTF8, "application/json")
            }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var artists = await provider.SearchArtistMetadataAsync("Daft Punk", limit: 8);

        var artist = Assert.Single(artists);
        Assert.Equal("deezer-artist-12345", artist.Id);
        Assert.Equal("Daft Punk", artist.Name);
        Assert.Equal("Artista", artist.Subtitle);
        Assert.Equal("https://img.test/daft-punk-xl.jpg", artist.AvatarUrl);
    }

    [Fact]
    public async Task DeezerArtistSearch_NormalizesCacheAndPropagatesCancellation()
    {
        var callCount = 0;
        const string deezerJson = """
            {
              "data": [
                { "id": 77, "name": "Coldplay", "picture_medium": "https://img.test/coldplay.jpg" }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref callCount);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deezerJson, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var first = await provider.SearchArtistMetadataAsync("Coldplay", limit: 8);
        var second = await provider.SearchArtistMetadataAsync("  coldplay  ", limit: 8);

        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(1, callCount);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SearchArtistMetadataAsync("Cancelled", limit: 8, cts.Token));
    }

    [Fact]
    public async Task DeezerArtistSearch_ReturnsEmptyOnHttpFailurePreservingLocalResults()
    {
        var failingFactory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Deezer unavailable")));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, failingFactory);

        var external = await provider.SearchArtistMetadataAsync("Radiohead", limit: 8);
        Assert.Empty(external);

        var local = new ArtistCardDto("catalog-artist-1", "Radiohead", "Artista", "https://img.test/local.jpg");
        var merged = CatalogRepositoryService.MergeArtistSearchResults("Radiohead", [local], external, limit: 12);

        var result = Assert.Single(merged);
        Assert.Equal("Radiohead", result.Name);
        Assert.Equal("https://img.test/local.jpg", result.AvatarUrl);
    }

    [Fact]
    public void Merge_CombinesLocalAndExternal_AndPreservesBestImage_WithoutGroupingDistinctSimilarNames()
    {
        var local = new ArtistCardDto("catalog-artist-1", "Daft Punk", "Artista", string.Empty);
        var deezer = new ArtistCardDto("deezer-artist-12345", "Daft Punk", "Artista", "https://img.test/daft.jpg");
        var other = new ArtistCardDto("deezer-artist-999", "Daft Punk Tribute", "Artista", "https://img.test/tribute.jpg");

        var merged = CatalogRepositoryService.MergeArtistSearchResults("Daft Punk", [local], [deezer, other], limit: 12);

        Assert.Equal(2, merged.Count);
        Assert.Equal("Daft Punk", merged[0].Name);
        Assert.Equal("https://img.test/daft.jpg", merged[0].AvatarUrl);
        Assert.Equal("Daft Punk Tribute", merged[1].Name);
    }

    [Fact]
    public async Task DeezerArtistSearch_CacheUsesCanonicalNormalizationAndSeparatesLimits()
    {
        var requests = new List<string>();
        const string deezerJson = """
            {
              "data": [
                { "id": 77, "name": "Coldplay", "picture_medium": "https://img.test/coldplay.jpg" }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deezerJson, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        Assert.Single(await provider.SearchArtistMetadataAsync("Beyoncé", limit: 8));
        Assert.Single(await provider.SearchArtistMetadataAsync("  BEYONCE  ", limit: 8));
        Assert.Single(requests);
        Assert.Contains("q=Beyonc%C3%A9", requests[0], StringComparison.Ordinal);
        Assert.Contains("limit=8", requests[0], StringComparison.Ordinal);

        Assert.Single(await provider.SearchArtistMetadataAsync("AC/DC", limit: 8));
        Assert.Single(await provider.SearchArtistMetadataAsync("ac dc", limit: 8));
        Assert.Equal(2, requests.Count);
        Assert.Contains("q=AC%2FDC", requests[1], StringComparison.Ordinal);

        Assert.Single(await provider.SearchArtistMetadataAsync("Beyoncé", limit: 5));
        Assert.Single(await provider.SearchArtistMetadataAsync("beyonce", limit: 5));
        Assert.Equal(3, requests.Count);
        Assert.Contains("limit=5", requests[2], StringComparison.Ordinal);

        await provider.SearchArtistMetadataAsync("Beyoncé", limit: 30);
        Assert.Equal(4, requests.Count);
        Assert.Contains("limit=25", requests[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildArtistCardsFromTracks_DoesNotInventArtistWithoutTextualEvidence()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);
        var track = new YouTubeCatalogTrack(
            "youtube", "video0001", "Random Song", "Unrelated Band", "Album", 200, string.Empty, string.Empty);

        var cards = await provider.BuildArtistCardsFromTracksAsync("Radiohead", [track]);

        Assert.Empty(cards);
        Assert.Equal(0, httpCalls);
    }
}
