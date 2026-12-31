using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Infrastructure.ListenBrainz;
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
        var db = new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new RecommendationService(db, new FakeYouTubeProvider(), cache, LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>(), TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        var seed = T("Song", "ArtistA");
        var c1 = T("Other", "ArtistA", "id1");
        var c2 = T("Other", "ArtistB", "id2");
        var res = svc.RankTrackRadioCandidates(seed, new[] { Candidate(c2), Candidate(c1) });
        Assert.Equal("id2", res[0].Track.ExternalId);
    }

    [Fact]
    public void NoHistory_StillRanks()
    {
        var db = new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new RecommendationService(db, new FakeYouTubeProvider(), cache, LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>(), TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        var seed = T("Song", "ArtistA");
        var c1 = T("Song2", "ArtistA", "id1");
        var res = svc.RankTrackRadioCandidates(seed, new[] { Candidate(c1) });
        Assert.Single(res);
    }

    [Fact]
    public void Diversity_CapsPerArtist()
    {
        var db = new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new RecommendationService(db, new FakeYouTubeProvider(), cache, LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>(), TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        var seed = T("Song", "ArtistA");
        var c = Enumerable.Range(0, 5).Select(i => T($"T{i}", "ArtistB", $"id{i}")).ToArray();
        var res = svc.RankTrackRadioCandidates(seed, c.Select(Candidate));
        Assert.True(res.Count <= 2);
    }

    [Fact]
    public void Deterministic_SameInput()
    {
        var db = new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new RecommendationService(db, new FakeYouTubeProvider(), cache, LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>(), TestDiscoveryRadarFactory.CreateEmpty(db, cache));
        var seed = T("Song", "ArtistA");
        var c = new[] { T("X", "B", "i1"), T("Y", "C", "i2") };
        var r1 = svc.RankTrackRadioCandidates(seed, c.Select(Candidate));
        var r2 = svc.RankTrackRadioCandidates(seed, c.Select(Candidate));
        Assert.Equal(r1.Select(x => x.Track.ExternalId), r2.Select(x => x.Track.ExternalId));
    }

    private static TrackRadioDiscoveryCandidate Candidate(YouTubeCatalogTrack track) =>
        new(track, TrackRadioCandidateSource.ListenBrainz);
}
