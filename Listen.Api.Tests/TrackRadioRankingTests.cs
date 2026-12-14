using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Tests;

public class TrackRadioRankingTests
{
    private static YouTubeCatalogTrack T(string title, string artist, string id = "abc12345678", int dur = 200) =>
        new("youtube", id, title, artist, "Album", dur, "", "");

    [Fact]
    public void SameArtistDoesNotReceiveAnArtificialRankingBoost()
    {
        var svc = new RecommendationService(new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options), new FakeYouTubeProvider(), new MemoryCache(new MemoryCacheOptions()), LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>());
        var seed = T("Song", "ArtistA");
        var c1 = T("Other", "ArtistA", "id1");
        var c2 = T("Other", "ArtistB", "id2");
        var res = svc.RankTrackRadioCandidates(seed, new[] { c2, c1 });
        Assert.Equal("id2", res[0].ExternalId);
    }

    [Fact]
    public void NoHistory_StillRanks()
    {
        var svc = new RecommendationService(new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options), new FakeYouTubeProvider(), new MemoryCache(new MemoryCacheOptions()), LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>());
        var seed = T("Song", "ArtistA");
        var c1 = T("Song2", "ArtistA", "id1");
        var res = svc.RankTrackRadioCandidates(seed, new[] { c1 }, null);
        Assert.Single(res);
    }

    [Fact]
    public void Diversity_CapsPerArtist()
    {
        var svc = new RecommendationService(new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options), new FakeYouTubeProvider(), new MemoryCache(new MemoryCacheOptions()), LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>());
        var seed = T("Song", "ArtistA");
        var c = Enumerable.Range(0, 5).Select(i => T($"T{i}", "ArtistB", $"id{i}")).ToArray();
        var res = svc.RankTrackRadioCandidates(seed, c);
        Assert.True(res.Count <= 2);
    }

    [Fact]
    public void Deterministic_SameInput()
    {
        var svc = new RecommendationService(new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options), new FakeYouTubeProvider(), new MemoryCache(new MemoryCacheOptions()), LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>());
        var seed = T("Song", "ArtistA");
        var c = new[] { T("X", "B", "i1"), T("Y", "C", "i2") };
        var r1 = svc.RankTrackRadioCandidates(seed, c);
        var r2 = svc.RankTrackRadioCandidates(seed, c);
        Assert.Equal(r1.Select(x => x.ExternalId), r2.Select(x => x.ExternalId));
    }
}
