using System.Net;
using System.Text;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class CatalogTrackDiscoveryTests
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
    public async Task ScenarioA_MetadataTrackWithoutYouTubeVideo_AppearsInDiscoveryAndResolvesUnavailable()
    {
        const string deezerJson = """
            {
              "data": [
                {
                  "id": 987654,
                  "title": "Obscure B-Side",
                  "duration": 215,
                  "artist": { "name": "Indie Band" },
                  "album": { "title": "Rare Demos", "cover_xl": "https://img.test/cover.jpg" }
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
        var ranker = new TrackRankingService();

        var metadataCandidates = await provider.SearchTrackMetadataAsync("Indie Band Obscure B-Side", limit: 10);
        var ranked = ranker.RankAndFilter(metadataCandidates, "Indie Band Obscure B-Side", includeHighConfidence: true);
        var results = ranker.ComposeSearchResults([], ranked, limit: 10);

        var track = Assert.Single(results);
        Assert.Equal("deezer", track.Provider);
        Assert.Equal("987654", track.ExternalId);
        Assert.Equal("Obscure B-Side", track.Title);
        Assert.Equal("Indie Band", track.Artist);
        Assert.Equal("Rare Demos", track.Album);
        Assert.Equal(215, track.DurationSeconds);
        Assert.Equal(string.Empty, track.StreamUrl);

        var resolution = Assert.IsType<Ok<PlaybackResolutionDto>>(
            PlaybackResolutionEndpoints.ResolvePlayback(new PlaybackResolveRequest(track.Provider, track.ExternalId, track.Title, track.Artist, track.Album, track.DurationSeconds, track.StreamUrl)));
        Assert.False(resolution.Value!.Available);
        Assert.Equal("UNAVAILABLE", resolution.Value.Modality);
    }

    [Fact]
    public void ScenarioB_WhenYouTubeAndMetadataExist_DeduplicatesPreferringYouTube()
    {
        var ranker = new TrackRankingService();
        var ytCandidate = new YouTubeSearchCandidate(
            new YouTubeCatalogTrack("youtube", "dQw4w9WgXcQ", "Never Gonna Give You Up", "Rick Astley", "", 213, "https://img.test/yt.jpg", "https://api.test/stream/dQw4w9WgXcQ"),
            ChannelId: "UCuAXFkgsw1L7xaCfnd5JJOw",
            ChannelTitle: "Rick Astley - Topic",
            Description: "Provided to YouTube",
            ViewCount: 1_000_000);
        var dzCandidate = new YouTubeSearchCandidate(
            new YouTubeCatalogTrack("deezer", "112233", "Never Gonna Give You Up", "Rick Astley", "Whenever You Need Somebody", 213, "https://img.test/dz.jpg", string.Empty),
            ChannelId: string.Empty,
            ChannelTitle: "Rick Astley",
            Description: string.Empty,
            ViewCount: 0);

        var ranked = ranker.RankAndFilter([ytCandidate, dzCandidate], "Rick Astley Never Gonna Give You Up", includeHighConfidence: true);
        var results = ranker.ComposeSearchResults([], ranked, limit: 10);

        var track = Assert.Single(results);
        Assert.Equal("youtube", track.Provider);
        Assert.Equal("dQw4w9WgXcQ", track.ExternalId);

        var resolution = Assert.IsType<Ok<PlaybackResolutionDto>>(
            PlaybackResolutionEndpoints.ResolvePlayback(new PlaybackResolveRequest(track.Provider, track.ExternalId, track.Title, track.Artist, track.Album, track.DurationSeconds, track.StreamUrl)));
        Assert.True(resolution.Value!.Available);
        Assert.Equal("YOUTUBE EMBED", resolution.Value.Modality);
    }

    [Fact]
    public void ScenarioCAndD_DeezerTrackIsNeverLicensedStream_AndReturnsUnavailable()
    {
        var resolve = Assert.IsType<Ok<PlaybackResolutionDto>>(
            PlaybackResolutionEndpoints.ResolvePlayback(new PlaybackResolveRequest("deezer", "555666", "Title", "Artist", "Album", 200, null)));
        var availability = Assert.IsType<Ok<TrackAvailabilityDto>>(
            PlaybackResolutionEndpoints.CheckAvailability(new PlaybackResolveRequest("deezer", "555666", "Title", "Artist", "Album", 200, null)));

        Assert.NotEqual("LICENSED STREAM", resolve.Value!.Modality);
        Assert.Equal("UNAVAILABLE", resolve.Value.Modality);
        Assert.False(resolve.Value.Available);

        Assert.NotEqual("LICENSED STREAM", availability.Value!.Modality);
        Assert.Equal("UNAVAILABLE", availability.Value.Modality);
        Assert.False(availability.Value.Available);
    }

    [Fact]
    public async Task ScenarioF_ExternalFailureReturnsEmptyWithoutThrowing_AndCancellationPropagates()
    {
        var failingFactory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Simulated Deezer outage")));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, failingFactory);

        var emptyOnFailure = await provider.SearchTrackMetadataAsync("Any Query", limit: 10);
        Assert.Empty(emptyOnFailure);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SearchTrackMetadataAsync("Cancelled Query", limit: 10, cts.Token));
    }

    [Fact]
    public void Enrichment_FillsMissingAlbumAndArtworkFromDuplicateWithoutOverwritingWinner()
    {
        var ranker = new TrackRankingService();
        var ytNoMeta = new YouTubeSearchCandidate(
            new YouTubeCatalogTrack("youtube", "yt123456789", "Yellow", "Coldplay", "", 266, "", "https://api.test/stream/yt123456789"),
            ChannelId: "UC_official",
            ChannelTitle: "Coldplay - Topic",
            Description: "Provided to YouTube",
            ViewCount: 500_000);
        var dzRich = new YouTubeSearchCandidate(
            new YouTubeCatalogTrack("deezer", "999111", "Yellow", "Coldplay", "Parachutes", 266, "https://img.test/parachutes.jpg", string.Empty),
            ChannelId: string.Empty,
            ChannelTitle: "Coldplay",
            Description: string.Empty,
            ViewCount: 0);

        var ranked = ranker.RankAndFilter([ytNoMeta, dzRich], "Coldplay Yellow", includeHighConfidence: true);
        var result = Assert.Single(ranked);

        Assert.Equal("youtube", result.Track.Provider);
        Assert.Equal("yt123456789", result.Track.ExternalId);
        Assert.Equal("https://api.test/stream/yt123456789", result.Track.StreamUrl);
        Assert.Equal("Parachutes", result.Track.Album);
        Assert.Equal("https://img.test/parachutes.jpg", result.Track.ArtworkUrl);
    }

    [Fact]
    public void Enrichment_PreservesValidWinnerAlbumAndArtwork()
    {
        var ranker = new TrackRankingService();
        var ytWithMeta = new YouTubeSearchCandidate(
            new YouTubeCatalogTrack("youtube", "yt987654321", "Clocks", "Coldplay", "A Rush of Blood", 307, "https://img.test/yt-clocks.jpg", "https://api.test/stream/yt987654321"),
            ChannelId: "UC_official",
            ChannelTitle: "Coldplay - Topic",
            Description: "Provided to YouTube",
            ViewCount: 500_000);
        var dzOther = new YouTubeSearchCandidate(
            new YouTubeCatalogTrack("deezer", "888222", "Clocks", "Coldplay", "Different Album", 307, "https://img.test/dz-clocks.jpg", string.Empty),
            ChannelId: string.Empty,
            ChannelTitle: "Coldplay",
            Description: string.Empty,
            ViewCount: 0);

        var ranked = ranker.RankAndFilter([ytWithMeta, dzOther], "Coldplay Clocks", includeHighConfidence: true);
        var result = Assert.Single(ranked);

        Assert.Equal("A Rush of Blood", result.Track.Album);
        Assert.Equal("https://img.test/yt-clocks.jpg", result.Track.ArtworkUrl);
    }

    [Fact]
    public async Task Cache_NormalizesEquivalentQueriesToAvoidRedundantDeezerCalls()
    {
        var callCount = 0;
        const string deezerJson = """
            {
              "data": [
                {
                  "id": 444555,
                  "title": "Fix You",
                  "duration": 295,
                  "artist": { "name": "Coldplay" },
                  "album": { "title": "X&Y", "cover_xl": "https://img.test/xy.jpg" }
                }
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

        var first = await provider.SearchTrackMetadataAsync("Coldplay", limit: 10);
        var second = await provider.SearchTrackMetadataAsync("  coldplay  ", limit: 10);

        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(1, callCount);
    }
}
