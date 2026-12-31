using System.Text.Json;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Listen.Api.Tests;

public class PlaybackEmbedCandidateCacheTests
{
    private static YouTubeSearchCandidate Candidate(
        string videoId,
        string title = "Bohemian Rhapsody",
        string artist = "Queen",
        string channelTitle = "Queen - Topic",
        int durationSeconds = 354) =>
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

    private static async Task<(int StatusCode, JsonElement Body)> ExecuteResolveAsync(
        PlaybackResolveRequest request,
        PlaybackEmbedCandidateCache? cache)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<JsonOptions>(_ => { });
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var buffer = new MemoryStream();
        http.Response.Body = buffer;

        var result = PlaybackResolutionEndpoints.ResolvePlayback(request, cache);
        await result.ExecuteAsync(http);

        buffer.Position = 0;
        using var doc = JsonDocument.Parse(buffer);
        return (http.Response.StatusCode, doc.RootElement.Clone());
    }

    [Fact]
    public void StoreAndGet_SameRecordingDifferentChannels_PreservesOrderedAlternatives()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        cache.StoreCandidates([
            Candidate("aaaaaaaaaaa", channelTitle: "Queen - Topic"),
            Candidate("bbbbbbbbbbb", channelTitle: "Queen Official"),
            Candidate("ccccccccccc", channelTitle: "Classic Rock Vault")
        ]);

        var byIdentity = cache.GetAlternatives("aaaaaaaaaaa", "Bohemian Rhapsody", "Queen", 354);
        Assert.Equal(2, byIdentity.Count);
        Assert.Equal("bbbbbbbbbbb", byIdentity[0].VideoId);
        Assert.Equal(1, byIdentity[0].Rank);
        Assert.Null(byIdentity[0].Embeddable);
        Assert.Equal("ccccccccccc", byIdentity[1].VideoId);
        Assert.Equal(2, byIdentity[1].Rank);
        Assert.Null(byIdentity[1].Embeddable);
    }

    [Fact]
    public void GetAlternatives_ReverseLookupByVideoId_WorksWithoutTitleOrArtist()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        cache.StoreCandidates([
            Candidate("aaaaaaaaaaa"),
            Candidate("bbbbbbbbbbb")
        ]);

        var reverse = cache.GetAlternatives("bbbbbbbbbbb");
        var alt = Assert.Single(reverse);
        Assert.Equal("aaaaaaaaaaa", alt.VideoId);
        Assert.Equal(1, alt.Rank);
        Assert.Null(alt.Embeddable);
    }

    [Fact]
    public void StoreCandidates_LimitsToFourAlternativesAndDeduplicatesVideoIds()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        cache.StoreCandidates([
            Candidate("vid00000001"),
            Candidate("vid00000001"),
            Candidate("vid00000002"),
            Candidate("vid00000002"),
            Candidate("vid00000003"),
            Candidate("vid00000004"),
            Candidate("vid00000005"),
            Candidate("vid00000006")
        ]);

        var alternatives = cache.GetAlternatives("vid00000001", "Bohemian Rhapsody", "Queen", 354);
        Assert.Equal(PlaybackEmbedCandidateCache.MaxAlternatives, alternatives.Count);
        Assert.DoesNotContain(alternatives, a => a.VideoId == "vid00000001");
        Assert.Equal(
            ["vid00000002", "vid00000003", "vid00000004", "vid00000005"],
            alternatives.Select(a => a.VideoId).ToArray());
    }

    [Fact]
    public void StoreCandidates_DoesNotGroupDifferentRecordings()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        cache.StoreCandidates([
            Candidate("aaaaaaaaaaa", title: "Song One", artist: "Artist A"),
            Candidate("bbbbbbbbbbb", title: "Song Two", artist: "Artist A"),
            Candidate("ccccccccccc", title: "Song One", artist: "Artist B")
        ]);

        Assert.Empty(cache.GetAlternatives("aaaaaaaaaaa", "Song One", "Artist A", 354));
        Assert.Empty(cache.GetAlternatives("bbbbbbbbbbb", "Song Two", "Artist A", 354));
        Assert.Empty(cache.GetAlternatives("ccccccccccc", "Song One", "Artist B", 354));
    }

    [Theory]
    [InlineData("Bohemian Rhapsody (Live)")]
    [InlineData("Bohemian Rhapsody (Cover)")]
    [InlineData("Bohemian Rhapsody (Remix)")]
    [InlineData("Bohemian Rhapsody (Karaoke)")]
    [InlineData("Bohemian Rhapsody (Instrumental)")]
    [InlineData("Bohemian Rhapsody (Remastered 2011)")]
    public void AreCompatibleRecordings_RejectsVariantsAndRemasters(string variantTitle)
    {
        Assert.False(PlaybackEmbedCandidateCache.AreCompatibleRecordings(
            referenceTitle: "Bohemian Rhapsody",
            referenceArtist: "Queen",
            referenceDurationSeconds: 354,
            candidateTitle: variantTitle,
            candidateArtist: "Queen",
            candidateDurationSeconds: 354));
    }

    [Fact]
    public void AreCompatibleRecordings_RejectsDurationOutsideTolerance()
    {
        Assert.False(PlaybackEmbedCandidateCache.AreCompatibleRecordings(
            referenceTitle: "Bohemian Rhapsody",
            referenceArtist: "Queen",
            referenceDurationSeconds: 354,
            candidateTitle: "Bohemian Rhapsody",
            candidateArtist: "Queen",
            candidateDurationSeconds: 450));
    }

    [Fact]
    public void DefaultTtl_MatchesTwentyMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(20), PlaybackEmbedCandidateCache.DefaultTtl);
    }

    [Fact]
    public async Task ResolvePlayback_ReturnsEmbedCandidatesOnCacheHit_AndPreservesPrimary()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        cache.StoreCandidates([
            Candidate("dQw4w9WgXcQ", title: "Never Gonna Give You Up", artist: "Rick Astley", durationSeconds: 213),
            Candidate("xYz12345678", title: "Never Gonna Give You Up", artist: "Rick Astley", durationSeconds: 214)
        ]);

        var req = new PlaybackResolveRequest("youtube", "dQw4w9WgXcQ", "Never Gonna Give You Up", "Rick Astley", "Album", 213, null);
        var (status, body) = await ExecuteResolveAsync(req, cache);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal("dQw4w9WgXcQ", body.GetProperty("embedVideoId").GetString());
        var candidates = body.GetProperty("embedCandidates");
        Assert.Equal(JsonValueKind.Array, candidates.ValueKind);
        Assert.Equal(1, candidates.GetArrayLength());
        Assert.Equal("xYz12345678", candidates[0].GetProperty("videoId").GetString());
        Assert.Equal(1, candidates[0].GetProperty("rank").GetInt32());
        Assert.Equal(JsonValueKind.Null, candidates[0].GetProperty("embeddable").ValueKind);
    }

    [Fact]
    public async Task ResolvePlayback_CacheMiss_ReturnsNullEmbedCandidatesAndKeepsPrimary()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var req = new PlaybackResolveRequest("youtube", "dQw4w9WgXcQ", "Never Gonna Give You Up", "Rick Astley", "Album", 213, null);
        var (status, body) = await ExecuteResolveAsync(req, cache);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal("dQw4w9WgXcQ", body.GetProperty("embedVideoId").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("embedCandidates").ValueKind);
    }

    [Fact]
    public void PlaybackResolutionDto_PositionalConstructorRemainsBackwardCompatible()
    {
        var dto = new PlaybackResolutionDto(
            "youtube",
            "dQw4w9WgXcQ",
            true,
            "YOUTUBE EMBED",
            null,
            "dQw4w9WgXcQ",
            null,
            null);

        Assert.Null(dto.EmbedCandidates);
        Assert.False(dto.DownloadAvailable);
        Assert.Null(dto.DownloadReason);
    }
}
