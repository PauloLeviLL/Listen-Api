using System.Text.Json;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Listen.Api.Tests;

public class PlaybackAlternativeResolverTests
{
    private static YouTubeSearchCandidate Candidate(
        string videoId,
        string title = "Heaven and Hell",
        string artist = "Black Sabbath",
        string channelTitle = "Black Sabbath - Topic",
        int durationSeconds = 418) =>
        new(
            Track: new YouTubeCatalogTrack(
                Provider: "youtube",
                ExternalId: videoId,
                Title: title,
                Artist: artist,
                Album: string.Empty,
                DurationSeconds: durationSeconds,
                ArtworkUrl: "https://img.test/cover.jpg",
                StreamUrl: string.Empty),
            ChannelId: $"UC{videoId}",
            ChannelTitle: channelTitle,
            Description: string.Empty,
            ViewCount: 0);

    private static PlaybackResolveAlternativesRequest Request(
        string provider = "youtube",
        string externalId = "primary0001",
        string? title = "Heaven and Hell",
        string? artist = "Black Sabbath",
        double? durationSeconds = 418,
        IReadOnlyList<string>? alreadyTried = null) =>
        new(provider, externalId, title, artist, "Heaven and Hell", durationSeconds, alreadyTried);

    [Fact]
    public async Task CacheHit_ReturnsAlternativesWithoutExternalSearch()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        cache.StoreCandidates([
            Candidate("primary0001"),
            Candidate("alt00000001"),
            Candidate("alt00000002")
        ]);

        var searchCalls = 0;
        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
        {
            searchCalls++;
            return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
        });

        var response = await resolver.ResolveAsync(Request(), "https://api.test");

        Assert.Equal(0, searchCalls);
        Assert.Equal(["alt00000001", "alt00000002"], response.EmbedCandidates.Select(c => c.VideoId).ToArray());
        Assert.Equal([1, 2], response.EmbedCandidates.Select(c => c.Rank).ToArray());
        Assert.All(response.EmbedCandidates, c => Assert.Null(c.Embeddable));
    }

    [Fact]
    public async Task CacheMiss_PerformsOnDemandSearch_AndPopulatesSharedCache()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var searchCalls = 0;

        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
        {
            searchCalls++;
            return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                Candidate("primary0001"),
                Candidate("alt00000001"),
                Candidate("alt00000002")
            ]);
        });

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Equal(1, searchCalls);
        Assert.Equal(["alt00000001", "alt00000002"], first.EmbedCandidates.Select(c => c.VideoId).ToArray());

        // Second call hits the shared C2 cache populated by the first on-demand resolution
        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Equal(1, searchCalls);
        Assert.Equal(["alt00000001", "alt00000002"], second.EmbedCandidates.Select(c => c.VideoId).ToArray());
    }

    [Fact]
    public async Task ColdCacheAfterRestart_ResolvesAlternativesOnDemand()
    {
        using var freshMemory = new MemoryCache(new MemoryCacheOptions());
        var freshCache = new PlaybackEmbedCandidateCache(freshMemory);
        var resolver = new PlaybackAlternativeResolver(freshCache, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([Candidate("altAfter001")]));

        var response = await resolver.ResolveAsync(Request(), "https://api.test");
        var alt = Assert.Single(response.EmbedCandidates);
        Assert.Equal("altAfter001", alt.VideoId);
    }

    [Fact]
    public async Task ExcludesPrimaryAndAlreadyTriedIds_AndDeduplicatesAndCapsAtFour()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                Candidate("primary0001"),
                Candidate("tried000001"),
                Candidate("alt00000001"),
                Candidate("alt00000001"),
                Candidate("alt00000002"),
                Candidate("alt00000003"),
                Candidate("alt00000004"),
                Candidate("alt00000005")
            ]));

        var response = await resolver.ResolveAsync(
            Request(alreadyTried: ["tried000001"]),
            "https://api.test");

        Assert.Equal(
            ["alt00000001", "alt00000002", "alt00000003", "alt00000004"],
            response.EmbedCandidates.Select(c => c.VideoId).ToArray());
    }

    [Fact]
    public async Task RejectsCoverLiveRemixIncompatibleRemasterArtistAndDuration()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                Candidate("cover000001", title: "Heaven and Hell (Cover)"),
                Candidate("live0000001", title: "Heaven and Hell (Live)"),
                Candidate("remix000001", title: "Heaven and Hell (Remix)"),
                Candidate("remaster001", title: "Heaven and Hell (2021 Remaster)"),
                Candidate("otherArt001", artist: "Other Band"),
                Candidate("badDur00001", durationSeconds: 200),
                Candidate("valid000001", title: "Heaven and Hell", artist: "Black Sabbath", durationSeconds: 420)
            ]));

        var response = await resolver.ResolveAsync(Request(), "https://api.test");
        var alt = Assert.Single(response.EmbedCandidates);
        Assert.Equal("valid000001", alt.VideoId);
    }

    [Fact]
    public async Task NoValidCandidates_ReturnsEmptyCollectionWithoutError()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                Candidate("cover000001", title: "Heaven and Hell (Cover)")
            ]));

        var response = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(response.EmbedCandidates);
    }

    [Theory]
    [InlineData("deezer", "12345678901")]
    [InlineData("youtube", "invalid-id")]
    [InlineData("youtube", "")]
    public async Task IncompatibleProviderOrInvalidRequest_ReturnsEmptyWithoutSearch(
        string provider,
        string externalId)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var searchCalls = 0;
        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
        {
            searchCalls++;
            return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
        });

        var response = await resolver.ResolveAsync(Request(provider: provider, externalId: externalId), "https://api.test");
        Assert.Equal(0, searchCalls);
        Assert.Empty(response.EmbedCandidates);
    }

    [Fact]
    public async Task ConcurrentRequestsForSameIdentity_CoalesceIntoSingleExternalSearch()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var searchCalls = 0;
        var gate = new TaskCompletionSource<IReadOnlyList<YouTubeSearchCandidate>>();

        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
        {
            Interlocked.Increment(ref searchCalls);
            return gate.Task;
        });

        var t1 = resolver.ResolveAsync(Request(), "https://api.test");
        var t2 = resolver.ResolveAsync(Request(), "https://api.test");
        gate.SetResult([Candidate("alt00000001")]);

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(1, searchCalls);
        Assert.Equal("alt00000001", Assert.Single(results[0].EmbedCandidates).VideoId);
        Assert.Equal("alt00000001", Assert.Single(results[1].EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task ExistingResolveEndpoint_RemainsUnchangedAndDoesNotSearchExternally()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<JsonOptions>(_ => { });
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var buffer = new MemoryStream();
        http.Response.Body = buffer;

        var result = PlaybackResolutionEndpoints.ResolvePlayback(
            new PlaybackResolveRequest("youtube", "primary0001", "Heaven and Hell", "Black Sabbath", null, 418, null),
            cache);
        await result.ExecuteAsync(http);

        buffer.Position = 0;
        using var doc = JsonDocument.Parse(buffer);
        Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
        Assert.Equal("primary0001", doc.RootElement.GetProperty("embedVideoId").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("embedCandidates").ValueKind);
    }
}
