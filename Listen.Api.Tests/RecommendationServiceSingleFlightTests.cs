using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class RecommendationServiceSingleFlightTests
{
    private const string BaseUrl = "https://api.listen.test";

    [Fact]
    public async Task ConcurrentCallsForSameUserAndVersionShareSingleExecution()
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
            return [Track("sf00000001A", "Song", "Artist")];
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc1 = new RecommendationService(db1, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db1, cache));
        var svc2 = new RecommendationService(db2, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db2, cache));

        var t1 = svc1.BuildRecommendationsAsync(userId, BaseUrl, CancellationToken.None);
        await started.Task;
        var t2 = svc2.BuildRecommendationsAsync(userId, BaseUrl, CancellationToken.None);

        release.SetResult();
        var results = await Task.WhenAll(t1, t2);

        Assert.Equal(1, calls);
        Assert.Equal(results[0].Shelves.Count, results[1].Shelves.Count);
    }

    [Fact]
    public async Task FirstCallerCancels_SecondCallerReceivesResult()
    {
        await using var db1 = NewDb();
        await using var db2 = NewDb();
        var userId = Guid.NewGuid();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var provider = new StubYouTubeProvider(async (_, _, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return [Track("sf00000002A", "Winner", "Artist")];
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc1 = new RecommendationService(db1, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db1, cache));
        var svc2 = new RecommendationService(db2, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db2, cache));

        using var cts1 = new CancellationTokenSource();
        var t1 = svc1.BuildRecommendationsAsync(userId, BaseUrl, cts1.Token);
        await started.Task;
        var t2 = svc2.BuildRecommendationsAsync(userId, BaseUrl, CancellationToken.None);

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);

        release.SetResult();
        var result = await t2;
        Assert.NotEmpty(result.Shelves);
    }

    [Fact]
    public async Task DifferentUsersExecuteIndependently()
    {
        await using var db1 = NewDb();
        await using var db2 = NewDb();
        var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var provider = new StubYouTubeProvider(async (_, _, ct) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1) startedA.TrySetResult();
            else startedB.TrySetResult();
            await release.Task.WaitAsync(ct);
            return [Track($"sf0000000{n}A", $"Song {n}", "Artist")];
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc1 = new RecommendationService(db1, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db1, cache));
        var svc2 = new RecommendationService(db2, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db2, cache));

        var t1 = svc1.BuildRecommendationsAsync(Guid.NewGuid(), BaseUrl, CancellationToken.None);
        var t2 = svc2.BuildRecommendationsAsync(Guid.NewGuid(), BaseUrl, CancellationToken.None);

        await Task.WhenAll(startedA.Task, startedB.Task).WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await Task.WhenAll(t1, t2);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task InvalidationDuringCalculationPreventsStaleCacheWriteAndNextCallHitsNewVersion()
    {
        await using var db = NewDb();
        var userId = Guid.NewGuid();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var provider = new StubYouTubeProvider(async (_, _, ct) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return [Track("old0000001A", "Old Song", "Old Artist")];
            }
            return [Track("new0000002A", "New Song", "New Artist")];
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new RecommendationService(db, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var oldTask = svc.BuildRecommendationsAsync(userId, BaseUrl, CancellationToken.None);
        await started.Task;

        svc.InvalidateUserRecommendations(userId);
        release.SetResult();
        await oldTask;

        // A versão nova não foi preenchida pelo cálculo da versão antiga.
        var fresh = await svc.BuildRecommendationsAsync(userId, BaseUrl, CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Contains(fresh.Shelves.SelectMany(s => s.Tracks), t => t.ExternalId == "new0000002A");

        // Chamada seguinte acerta o cache da versão nova.
        await svc.BuildRecommendationsAsync(userId, BaseUrl, CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FailureDoesNotPoisonRegistryAndAllowsRetry()
    {
        await using var db = NewDb();
        var userId = Guid.NewGuid();
        var calls = 0;

        var provider = new StubYouTubeProvider((_, _, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
                return Task.FromException<IReadOnlyList<YouTubeCatalogTrack>>(new InvalidOperationException("boom"));
            return Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([Track("ok00000001A", "Recovered", "Artist")]);
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new RecommendationService(db, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        // Trending failure is caught inside BuildRecommendationsFromInputsAsync and produces safe fallback.
        var first = await svc.BuildRecommendationsAsync(userId, BaseUrl, CancellationToken.None);
        Assert.NotNull(first);

        // Direct single-flight failure propagates and frees the registry for retry.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RunSingleFlightAsync("direct-fail", _ => throw new InvalidOperationException("sync"), CancellationToken.None));

        var recovered = await svc.RunSingleFlightAsync(
            "direct-fail",
            _ => Task.FromResult(new RecommendationsResponse([], [])),
            CancellationToken.None);
        Assert.NotNull(recovered);
    }

    private static YouTubeCatalogTrack Track(string id, string title, string artist) =>
        new("youtube", id, title, artist, "Album", 200, "https://img/a.jpg", $"{BaseUrl}/api/catalog/stream/{id}");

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
