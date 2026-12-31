using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class RecommendationServiceStage1Tests
{
    private const string BaseUrl = "https://api.listen.test";

    [Fact]
    public async Task BuildRecommendations_UsesTrendingLimit24AndRunsPoolInParallel()
    {
        await using var db = NewDb();
        var user = new User { Username = "rec_user", Name = "Rec User", Email = "rec@example.com" };
        db.Users.Add(user);
        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = user.Id,
            Provider = "youtube",
            ExternalId = "seed000001A",
            Title = "Seed Track",
            Artist = "Radiohead",
            Album = "OK Computer",
            DurationSeconds = 200,
            PlayCount = 5,
            CompletedCount = 4,
            IsLiked = true,
            LastInteractedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var trendingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBoth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int? trendingLimit = null;

        var provider = new StubYouTubeProvider(async (query, limit, ct) =>
        {
            if (query == "top hits brasil oficial topic")
            {
                trendingLimit = limit;
                trendingStarted.TrySetResult();
                await releaseBoth.Task.WaitAsync(ct);
                return [Track("trend00001A", "Trending Song", "Artist T")];
            }

            poolStarted.TrySetResult();
            await releaseBoth.Task.WaitAsync(ct);
            return [Track("pool000001A", "Pool Song", "Radiohead")];
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new RecommendationService(db, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var recTask = service.BuildRecommendationsAsync(user.Id, BaseUrl, CancellationToken.None);

        // Ambas as operações precisam ter iniciado ANTES de liberar qualquer uma delas.
        await Task.WhenAll(trendingStarted.Task, poolStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        releaseBoth.SetResult();

        var response = await recTask;
        Assert.Equal(24, trendingLimit);
        Assert.NotEmpty(response.Shelves);
    }

    [Fact]
    public async Task BuildRecommendations_IsolatesIndividualPoolQueryFailure()
    {
        await using var db = NewDb();
        var user = new User { Username = "rec_user2", Name = "Rec User 2", Email = "rec2@example.com" };
        db.Users.Add(user);
        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = user.Id,
            Provider = "youtube",
            ExternalId = "seed000002A",
            Title = "Seed Track 2",
            Artist = "Radiohead",
            Album = "OK Computer",
            DurationSeconds = 200,
            PlayCount = 5,
            CompletedCount = 4,
            LastInteractedAtUtc = DateTime.UtcNow
        });
        db.UserSearchLogs.Add(new UserSearchLog { UserId = user.Id, Query = "fail-query", SearchedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var provider = new StubYouTubeProvider((query, _, _) =>
        {
            if (query == "fail-query")
                return Task.FromException<IReadOnlyList<YouTubeCatalogTrack>>(new HttpRequestException("provider error"));
            if (query == "top hits brasil oficial topic")
                return Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([Track("trend00002A", "Trend 2", "Artist T")]);
            return Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([Track("pool000002A", "Surviving Song", "Radiohead")]);
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new RecommendationService(db, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        var response = await service.BuildRecommendationsAsync(user.Id, BaseUrl, CancellationToken.None);
        var allIds = response.Shelves.SelectMany(s => s.Tracks).Select(t => t.ExternalId).ToHashSet();
        Assert.Contains("pool000002A", allIds);
        Assert.Contains("trend00002A", allIds);
    }

    [Fact]
    public async Task BuildRecommendations_PropagatesCancellation()
    {
        await using var db = NewDb();
        var user = new User { Username = "rec_user3", Name = "Rec User 3", Email = "rec3@example.com" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var provider = new StubYouTubeProvider((_, _, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([]);
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new RecommendationService(db, provider, cache, NullLogger<RecommendationService>.Instance, TestDiscoveryRadarFactory.CreateEmpty(db, cache));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.BuildRecommendationsAsync(user.Id, BaseUrl, cts.Token));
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
