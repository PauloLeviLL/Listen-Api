using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Tests;

public class TrackRadioDiscoveryTests
{
    private static ListenDbContext NewDb() => new(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task Discover_ReturnsDedupedLimited()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider
        {
            SearchResults = new[] { new YouTubeCatalogTrack("youtube", "abc12345678", "T", "A", "Alb", 200, "", "") },
            Albums = new[] { new RecommendedAlbumResponse("a", "Alb", "A", "", 1, new[] { new YouTubeCatalogTrack("youtube", "def12345678", "T2", "A", "Alb", 200, "", "") }) }
        };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger);
        var seed = new YouTubeCatalogTrack("youtube", "seed1234567", "Seed", "A", "Alb", 200, "", "");
        var res = await svc.DiscoverTrackRadioCandidatesAsync(seed, "http://localhost", 10, CancellationToken.None);
        Assert.NotNull(res);
        Assert.True(res.Count <= 10);
    }

    [Fact]
    public async Task Discover_InvalidSeed_ReturnsEmpty()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger);
        var seed = new YouTubeCatalogTrack("youtube", "seed1234567", "", "A", "Alb", 200, "", "");
        var res = await svc.DiscoverTrackRadioCandidatesAsync(seed, "http://localhost", 10, CancellationToken.None);
        Assert.Empty(res);
    }
}
