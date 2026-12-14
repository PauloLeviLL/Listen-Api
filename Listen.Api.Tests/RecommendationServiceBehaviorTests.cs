using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Tests;

public class RecommendationServiceBehaviorTests
{
    private static ListenDbContext NewDb() => new(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task NoHistory_ReturnsColdStartPayload()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider { SearchResults = new[] { new YouTubeCatalogTrack("youtube", "abc12345678", "T", "A", "Alb", 200, "", "") } };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger);

        var res = await svc.BuildRecommendationsAsync(Guid.NewGuid(), "http://localhost", CancellationToken.None);
        Assert.NotNull(res);
        Assert.NotEmpty(res.Shelves);
    }

    [Fact]
    public async Task EmptyCandidateSource_DoesNotThrow()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider { SearchResults = Array.Empty<YouTubeCatalogTrack>() };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger);

        var res = await svc.BuildRecommendationsAsync(Guid.NewGuid(), "http://localhost", CancellationToken.None);
        Assert.NotNull(res);
    }

    [Fact]
    public async Task SearchThrows_DoesNotCrashEntireGeneration()
    {
        using var db = NewDb();
        var youtube = new FakeYouTubeProvider { ThrowOnSearch = new HttpRequestException("boom") };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger);

        var res = await svc.BuildRecommendationsAsync(Guid.NewGuid(), "http://localhost", CancellationToken.None);
        Assert.NotNull(res);
    }
}
