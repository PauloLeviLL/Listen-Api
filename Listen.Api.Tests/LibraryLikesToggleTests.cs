using System.Security.Claims;
using Listen.Api.Contracts;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class LibraryLikesToggleTests
{
    private static ListenDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"likes-toggle-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static ClaimsPrincipal CreatePrincipal(Guid userId) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"));

    private sealed class StubYouTubeProvider : IYouTubeProvider
    {
        public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);
        public Task<IReadOnlyList<YouTubeSearchCandidate>> SearchDetailedAsync(string query, string baseUrl, int limit = 25, bool officialOnly = true, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
        public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(string query, string baseUrl, int limit = 24, bool officialOnly = true, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([]);
        public Task<IReadOnlyList<YouTubeSearchCandidate>> SearchTrackMetadataAsync(string query, int limit = 18, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
        public Task<IReadOnlyList<ArtistCardDto>> SearchArtistMetadataAsync(string query, int limit = 8, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ArtistCardDto>>([]);
        public Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(string artistName, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecommendedAlbumResponse>>([]);
    }

    [Fact]
    public async Task ToggleLikeAsync_LikesAndUnlikesTrackAtomicallyWithNormalization()
    {
        await using var db = CreateDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var recommender = new RecommendationService(db, new StubYouTubeProvider(), cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        var userId = Guid.NewGuid();
        var principal = CreatePrincipal(userId);

        var rawTrack = new YouTubeCatalogTrack(
            "  YouTube  ",
            "  dQw4w9WgXcQ  ",
            new string('T', 400),
            new string('A', 250),
            new string('B', 250),
            213,
            "https://img.example/" + new string('x', 600),
            string.Empty);

        var likeResult = await LibraryEndpoints.ToggleLikeAsync(rawTrack, principal, db, recommender);
        Assert.NotNull(likeResult);

        var storedRef = Assert.Single(await db.TrackReferences.ToListAsync());
        var storedSignal = Assert.Single(await db.UserTrackSignals.ToListAsync());
        Assert.Equal("youtube", storedRef.Provider);
        Assert.Equal("dQw4w9WgXcQ", storedRef.ExternalId);
        Assert.Equal(300, storedRef.Title.Length);
        Assert.Equal(200, storedRef.Artist.Length);
        Assert.Equal(200, storedRef.Album.Length);
        Assert.Equal(512, storedRef.ArtworkUrl!.Length);
        Assert.True(storedSignal.IsLiked);
        Assert.Equal("youtube", storedSignal.Provider);
        Assert.Equal("dQw4w9WgXcQ", storedSignal.ExternalId);

        // Unlike with different casing still matches the normalized row.
        var unlikeTrack = rawTrack with { Provider = "YOUTUBE" };
        await LibraryEndpoints.ToggleLikeAsync(unlikeTrack, principal, db, recommender);

        Assert.Empty(await db.TrackReferences.ToListAsync());
        var updatedSignal = Assert.Single(await db.UserTrackSignals.ToListAsync());
        Assert.False(updatedSignal.IsLiked);
    }

    [Fact]
    public async Task ToggleLikeAsync_InvalidReference_ReturnsBadRequestWithoutPersisting()
    {
        await using var db = CreateDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var recommender = new RecommendationService(db, new StubYouTubeProvider(), cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        var principal = CreatePrincipal(Guid.NewGuid());

        var emptyResult = await LibraryEndpoints.ToggleLikeAsync(
            new YouTubeCatalogTrack("", "abc123", "Title", "Artist", "", 100, "", ""),
            principal, db, recommender);
        var tooLongResult = await LibraryEndpoints.ToggleLikeAsync(
            new YouTubeCatalogTrack("youtube", new string('z', 200), "Title", "Artist", "", 100, "", ""),
            principal, db, recommender);

        Assert.Equal(400, (emptyResult as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(400, (tooLongResult as IStatusCodeHttpResult)?.StatusCode);
        Assert.Empty(await db.TrackReferences.ToListAsync());
        Assert.Empty(await db.UserTrackSignals.ToListAsync());
    }

    [Fact]
    public async Task ToggleLikeAsync_DifferentTracks_RemainIndependent()
    {
        await using var db = CreateDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var recommender = new RecommendationService(db, new StubYouTubeProvider(), cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        var principal = CreatePrincipal(Guid.NewGuid());

        await LibraryEndpoints.ToggleLikeAsync(
            new YouTubeCatalogTrack("youtube", "aaa0000001A", "One", "Artist", "", 100, "", ""),
            principal, db, recommender);
        await LibraryEndpoints.ToggleLikeAsync(
            new YouTubeCatalogTrack("deezer", "123456", "Two", "Artist", "", 120, "", ""),
            principal, db, recommender);

        var refs = await db.TrackReferences.ToListAsync();
        Assert.Equal(2, refs.Count);
        Assert.Contains(refs, r => r.Provider == "youtube" && r.ExternalId == "aaa0000001A");
        Assert.Contains(refs, r => r.Provider == "deezer" && r.ExternalId == "123456");
    }
}
