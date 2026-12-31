using System.Security.Claims;
using Listen.Api.Contracts;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class LibraryLikedAlbumsTests
{
    private static ListenDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"liked-albums-{Guid.NewGuid():N}")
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
    public async Task ToggleLikedAlbumAsync_LikesAndUnlikesWithNormalizationAndNoDuplicates()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var principal = CreatePrincipal(userId);

        var album = new RecommendedAlbumResponse(
            "artist-album-deezer-100",
            new string('T', 300),
            new string('A', 250),
            "https://img.example/" + new string('x', 600),
            10,
            [],
            "  Deezer ",
            " 100 ",
            TracksLoaded: false);

        await LibraryEndpoints.ToggleLikedAlbumAsync(album, principal, db);

        var stored = Assert.Single(await db.LikedAlbums.ToListAsync());
        Assert.Equal("deezer", stored.Provider);
        Assert.Equal("100", stored.ExternalId);
        Assert.Equal(250, stored.Title.Length);
        Assert.Equal(200, stored.Artist.Length);
        Assert.Equal(512, stored.ArtworkUrl!.Length);
        Assert.Equal(10, stored.TrackCount);

        var list = await LibraryEndpoints.GetLikedAlbumsAsync(db, userId);
        var dto = Assert.Single(list);
        Assert.Equal("deezer", dto.SourceProvider);
        Assert.Equal("100", dto.SourceAlbumId);
        Assert.Equal("deezer:100", dto.Id);

        // Unlike with different casing matches the same normalized row.
        await LibraryEndpoints.ToggleLikedAlbumAsync(album with { SourceProvider = "DEEZER" }, principal, db);
        Assert.Empty(await db.LikedAlbums.ToListAsync());
    }

    [Fact]
    public async Task ToggleLikedAlbumAsync_IsolatesUsersAndKeepsSeparateFromLikedTracks()
    {
        await using var db = CreateDbContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var recommender = new RecommendationService(db, new StubYouTubeProvider(), cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        await LibraryEndpoints.ToggleLikedAlbumAsync(
            new RecommendedAlbumResponse("id-1", "Shared ID Album", "Artist", "", 8, [], "deezer", "12345", false),
            CreatePrincipal(userA),
            db);

        await LibraryEndpoints.ToggleLikeAsync(
            new YouTubeCatalogTrack("deezer", "12345", "Shared ID Track", "Artist", "", 180, "", ""),
            CreatePrincipal(userA),
            db,
            recommender);

        Assert.Single(await LibraryEndpoints.GetLikedAlbumsAsync(db, userA));
        Assert.Empty(await LibraryEndpoints.GetLikedAlbumsAsync(db, userB));
        Assert.Single(await db.TrackReferences.Where(t => t.UserId == userA).ToListAsync());
        Assert.Single(await db.LikedAlbums.Where(a => a.UserId == userA).ToListAsync());
    }

    [Fact]
    public async Task ToggleLikedAlbumAsync_InvalidReference_ReturnsBadRequest()
    {
        await using var db = CreateDbContext();
        var principal = CreatePrincipal(Guid.NewGuid());

        var emptyResult = await LibraryEndpoints.ToggleLikedAlbumAsync(
            new RecommendedAlbumResponse("  ", "Title", "Artist", "", 0, [], null, null, false),
            principal,
            db);
        var tooLongResult = await LibraryEndpoints.ToggleLikedAlbumAsync(
            new RecommendedAlbumResponse("id", "Title", "Artist", "", 0, [], "deezer", new string('9', 150), false),
            principal,
            db);

        Assert.Equal(400, (emptyResult as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(400, (tooLongResult as IStatusCodeHttpResult)?.StatusCode);
        Assert.Empty(await db.LikedAlbums.ToListAsync());
    }
}
