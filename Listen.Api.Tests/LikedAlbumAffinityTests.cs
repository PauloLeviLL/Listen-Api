using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class LikedAlbumAffinityTests
{
    private static ListenDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"liked-album-affinity-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static YouTubeCatalogTrack MakeTrack(string id, string artist, string title, string album) =>
        new("youtube", id, title, artist, album, 240, "https://example.com/art.jpg", $"https://example.com/api/catalog/stream/youtube/{id}");

    [Fact]
    public void ApplyLikedAlbumAffinities_AddsAlbumAndArtistScoreAndDeduplicates()
    {
        var artistScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var albumScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var likedAlbums = new List<LikedAlbum>
        {
            new() { Provider = "youtube", ExternalId = "OLAK5uy_1", Artist = "Dream Theater", Title = "Images and Words" },
            new() { Provider = "youtube", ExternalId = "OLAK5uy_1", Artist = "Dream Theater", Title = "Images and Words" },
            new() { Provider = "youtube", ExternalId = "OLAK5uy_2", Artist = "Dream Theater", Title = "Images and Words" },
            new() { Provider = "youtube", ExternalId = "OLAK5uy_3", Artist = "", Title = "Orphan Album" },
            new() { Provider = "youtube", ExternalId = "OLAK5uy_4", Artist = "Artista", Title = "Generic Album" }
        };

        RecommendationService.ApplyLikedAlbumAffinities(likedAlbums, artistScores, albumScores);

        Assert.Single(albumScores);
        Assert.Equal(4.5, albumScores["Dream Theater::Images and Words"], 6);
        Assert.Single(artistScores);
        Assert.Equal(4.5 * 0.75, artistScores["Dream Theater"], 6);
    }

    [Fact]
    public async Task BuildRecommendationsAsync_UsesOnlyCurrentUsersLikedAlbumsWithoutCreatingTrackSignals()
    {
        await using var db = CreateDb();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        db.LikedAlbums.Add(new LikedAlbum
        {
            UserId = userA,
            Provider = "youtube",
            ExternalId = "alb_user_a",
            Artist = "Opeth",
            Title = "Damnation",
            CreatedAtUtc = DateTime.UtcNow
        });
        db.LikedAlbums.Add(new LikedAlbum
        {
            UserId = userB,
            Provider = "youtube",
            ExternalId = "alb_user_b",
            Artist = "Pop Star",
            Title = "Pop Hit Album",
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var queries = new List<string>();
        var youtube = new FakeYouTubeProvider(query =>
        {
            queries.Add(query);
            return query.Contains("Opeth", StringComparison.OrdinalIgnoreCase)
                ? [MakeTrack("opethvid001", "Opeth", "Windowpane", "Damnation")]
                : [MakeTrack("trendvid001", "Generic Artist", "Generic Song", "Generic Album")];
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new RecommendationService(
            db,
            youtube,
            cache,
            NullLogger<RecommendationService>.Instance,
            TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var response = await svc.BuildRecommendationsAsync(userA, "https://example.com");

        // User A's liked album boosted Opeth into the active candidate queries and Daily Mix.
        Assert.Contains(queries, q => q.Contains("Opeth", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(queries, q => q.Contains("Pop Star", StringComparison.OrdinalIgnoreCase));

        var daily = Assert.Single(response.Shelves, s => s.Id == "daily-mix");
        Assert.Contains(daily.Tracks, t => t.ExternalId == "opethvid001");

        // Must NOT create fake UserTrackSignals or track likes.
        Assert.Empty(await db.UserTrackSignals.ToListAsync());
    }

    private sealed class FakeYouTubeProvider(Func<string, IReadOnlyList<YouTubeCatalogTrack>> search) : IYouTubeProvider
    {
        public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);

        public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(string query, string baseUrl, int limit = 25, bool officialOnly = true, CancellationToken ct = default) =>
            Task.FromResult(search(query));

        public Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(string artistName, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecommendedAlbumResponse>>([]);
    }
}
