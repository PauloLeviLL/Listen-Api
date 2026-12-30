using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class CatalogOverviewResolutionTests
{
    private const string BaseUrl = "https://api.listen.test";

    [Fact]
    public async Task UsesLocalCatalogAndSkipsExternalSearchWhenSixStrongMatchesExist()
    {
        await using var db = NewDb();
        var repo = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        var localTracks = Enumerable.Range(1, 6)
            .Select(i => Candidate($"Radiohead Song {i}", "Radiohead", "OK Computer", $"ytLocal00{i}A"))
            .ToList();
        await repo.PersistRankedCandidatesAsync(localTracks);

        var externalCalls = 0;
        var result = await CatalogEndpoints.ResolveOverviewTracksAsync(
            "Radiohead",
            BaseUrl,
            ranker,
            repo,
            (_, _, _, _) =>
            {
                externalCalls++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            CancellationToken.None);

        Assert.Equal(0, externalCalls);
        Assert.Equal(6, result.Count);
        Assert.All(result, t => Assert.Equal("youtube", t.Provider));
    }

    [Fact]
    public async Task CallsExternalSearchAndMergesWithLocalWhenMatchesAreInsufficient()
    {
        await using var db = NewDb();
        var repo = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        await repo.PersistRankedCandidatesAsync([
            Candidate("Radiohead Local", "Radiohead", "Pablo Honey", "ytLocal001A")
        ]);

        var externalCalls = 0;
        var result = await CatalogEndpoints.ResolveOverviewTracksAsync(
            "Radiohead",
            BaseUrl,
            ranker,
            repo,
            (_, _, _, _) =>
            {
                externalCalls++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    new YouTubeSearchCandidate(
                        new YouTubeCatalogTrack(
                            "youtube", "ytExter002B", "Radiohead External", "Radiohead",
                            "In Rainbows", 210, "https://img/ext.jpg", $"{BaseUrl}/api/catalog/stream/ytExter002B"),
                        "ch-1", "Radiohead - Topic", string.Empty, 1000)
                ]);
            },
            CancellationToken.None);

        Assert.Equal(1, externalCalls);
        Assert.Contains(result, t => t.ExternalId == "ytLocal001A");
        Assert.Contains(result, t => t.ExternalId == "ytExter002B");
        Assert.Equal(2, await db.CatalogTrackSources.CountAsync());
    }

    [Fact]
    public async Task DeduplicatesLocalAndExternalTracksAndSkipsPersistWhenExternalIsEmpty()
    {
        await using var db = NewDb();
        var repo = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        await repo.PersistRankedCandidatesAsync([
            Candidate("Creep", "Radiohead", "Pablo Honey", "ytDupe0001A")
        ]);

        var result = await CatalogEndpoints.ResolveOverviewTracksAsync(
            "Radiohead",
            BaseUrl,
            ranker,
            repo,
            (_, _, _, _) => Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                new YouTubeSearchCandidate(
                    new YouTubeCatalogTrack(
                        "youtube", "ytDupe0001A", "Creep", "Radiohead",
                        "Pablo Honey", 238, "https://img/local.jpg", $"{BaseUrl}/api/catalog/stream/ytDupe0001A"),
                    "ch-1", "Radiohead - Topic", string.Empty, 5000)
            ]),
            CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("ytDupe0001A", result[0].ExternalId);
    }

    [Fact]
    public async Task EmptyQueryReturnsEmptyWithoutCallingExternalSearch()
    {
        await using var db = NewDb();
        var repo = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();

        var externalCalls = 0;
        var result = await CatalogEndpoints.ResolveOverviewTracksAsync(
            "   ",
            BaseUrl,
            ranker,
            repo,
            (_, _, _, _) =>
            {
                externalCalls++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            CancellationToken.None);

        Assert.Equal(0, externalCalls);
        Assert.Empty(result);
    }

    [Fact]
    public async Task CancelledTokenPropagatesCancellation()
    {
        await using var db = NewDb();
        var repo = new CatalogRepositoryService(db);
        var ranker = new TrackRankingService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CatalogEndpoints.ResolveOverviewTracksAsync(
                "Radiohead",
                BaseUrl,
                ranker,
                repo,
                (_, _, _, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
                },
                cts.Token));
    }

    private static RankedCandidate Candidate(string title, string artist, string album, string videoId) =>
        new(
            new YouTubeCatalogTrack(
                "youtube", videoId, title, artist, album, 200, "https://img/cover.jpg",
                $"{BaseUrl}/api/catalog/stream/{videoId}"),
            OfficialTrustLevel.ConfirmedOfficial,
            AuthenticityScore: 95,
            PopularityScore: 50,
            CanonicalKey: YouTubeProvider.BuildCanonicalTrackKey(artist, title),
            ChannelId: "ch-official",
            ChannelTitle: $"{artist} - Topic");

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}
