using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Tests;

public class FakeYouTubeProvider : IYouTubeProvider
{
    public IReadOnlyList<YouTubeCatalogTrack> SearchResults { get; set; } = Array.Empty<YouTubeCatalogTrack>();
    public IReadOnlyList<RecommendedAlbumResponse> Albums { get; set; } = Array.Empty<RecommendedAlbumResponse>();
    public Exception? ThrowOnSearch { get; set; }
    public Exception? ThrowOnAlbums { get; set; }

    public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
        Task.FromResult<YouTubeCatalogTrack?>(SearchResults.FirstOrDefault());

    public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(string query, string baseUrl, int limit = 25, bool officialOnly = true, CancellationToken ct = default)
    {
        if (ThrowOnSearch is not null) throw ThrowOnSearch;
        return Task.FromResult(SearchResults);
    }

    public Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(string artistName, string baseUrl, CancellationToken ct = default)
    {
        if (ThrowOnAlbums is not null) throw ThrowOnAlbums;
        return Task.FromResult(Albums);
    }
}

public class RecommendationServiceConstructionTests
{
    [Fact]
    public void CanConstruct_WithSubstitutableDependencies()
    {
        using var db = new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var youtube = new FakeYouTubeProvider();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>();
        var svc = new RecommendationService(db, youtube, cache, logger, TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        Assert.NotNull(svc);
    }
}
