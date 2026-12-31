using Listen.Api.Contracts;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class RecommendationCacheKeyTests
{
    [Fact]
    public void BuildRecommendationsCacheKey_UsesV11AndSeparatesUserAndVersionWithoutBaseUrl()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var keyA1 = RecommendationService.BuildRecommendationsCacheKey(userA, 1);
        var keyA2 = RecommendationService.BuildRecommendationsCacheKey(userA, 2);
        var keyB1 = RecommendationService.BuildRecommendationsCacheKey(userB, 1);

        Assert.StartsWith("recs:v16:", keyA1, StringComparison.Ordinal);
        Assert.DoesNotContain("http", keyA1, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(keyA1, keyA2);
        Assert.NotEqual(keyA1, keyB1);
    }

    [Fact]
    public async Task DifferentHostsShareCacheAndSingleFlightWithOwnStreamUrls()
    {
        await using var db1 = NewDb();
        await using var db2 = NewDb();
        var userId = Guid.NewGuid();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var provider = new StubYouTubeProvider(async (_, _, ct) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return [new YouTubeCatalogTrack("youtube", "rc00000001A", "Song", "Artist", "Album", 200, "https://img/a.jpg", "http://wrong-host/stream")];
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc1 = new RecommendationService(db1, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db1, cache));
        var svc2 = new RecommendationService(db2, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db2, cache));

        var t1 = svc1.BuildRecommendationsAsync(userId, "http://host-a", CancellationToken.None);
        await started.Task;
        var t2 = svc2.BuildRecommendationsAsync(userId, "https://host-b", CancellationToken.None);

        release.SetResult();
        var r1 = await t1;
        var r2 = await t2;

        Assert.Equal(1, calls);
        Assert.Equal("http://host-a/api/catalog/stream/rc00000001A", r1.Shelves[0].Tracks[0].StreamUrl);
        Assert.Equal("https://host-b/api/catalog/stream/rc00000001A", r2.Shelves[0].Tracks[0].StreamUrl);

        // Cache hit com terceiro host não repete chamada externa nem vaza URL anterior.
        var r3 = await svc1.BuildRecommendationsAsync(userId, "https://host-c", CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal("https://host-c/api/catalog/stream/rc00000001A", r3.Shelves[0].Tracks[0].StreamUrl);
    }

    [Fact]
    public void RebindRecommendationsStreamUrls_RebindsShelvesAndAlbumsWithoutMutatingCache()
    {
        var track = new YouTubeCatalogTrack("youtube", "rc00000002A", "T", "A", "Al", 180, "https://img/x.jpg", string.Empty);
        var original = new RecommendationsResponse(
            [new RecommendationShelfResponse("s1", "S1", "Sub", [track])],
            [new RecommendedAlbumResponse("al1", "Al", "A", "https://img/x.jpg", 1, [track])]);

        var rebound = RecommendationService.RebindRecommendationsStreamUrls(original, "https://host-z");

        Assert.Equal(string.Empty, original.Shelves[0].Tracks[0].StreamUrl);
        Assert.Equal(string.Empty, original.Albums[0].Tracks[0].StreamUrl);
        Assert.Equal("https://host-z/api/catalog/stream/rc00000002A", rebound.Shelves[0].Tracks[0].StreamUrl);
        Assert.Equal("https://host-z/api/catalog/stream/rc00000002A", rebound.Albums[0].Tracks[0].StreamUrl);
    }

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class StubYouTubeProvider(
        Func<string, int, CancellationToken, Task<IReadOnlyList<YouTubeCatalogTrack>>> onSearch) : IYouTubeProvider
    {
        public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
            string query, string baseUrl, int limit = 20, bool officialOnly = true, CancellationToken ct = default) =>
            onSearch(query, limit, ct);

        public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);

        public Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(
            string artistName, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecommendedAlbumResponse>>([]);
    }
}
