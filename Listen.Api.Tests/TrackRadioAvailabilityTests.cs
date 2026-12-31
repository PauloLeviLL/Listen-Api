using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Tests;

public class TrackRadioAvailabilityTests
{
    private static YouTubeCatalogTrack T(string title, string artist, string id = "abc12345678") =>
        new("youtube", id, title, artist, "Album", 200, "", "");

    private static RecommendationService NewSvc()
    {
        var db = new ListenDbContext(new DbContextOptionsBuilder<ListenDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new(db,
            new FakeYouTubeProvider(), cache,
            LoggerFactory.Create(b => { }).CreateLogger<RecommendationService>(),
            TestDiscoveryRadarFactory.CreateEmpty(db, cache));
    }

    [Fact]
    public async Task AllPlayable_ReturnsAll()
    {
        var svc = NewSvc();
        var c = new[] { T("A", "X", "id1"), T("B", "Y", "id2") };
        var res = await svc.FilterPlayableTrackRadioCandidatesAsync(c, (t, ct) => Task.FromResult(true));
        Assert.Equal(2, res.Count);
    }

    [Fact]
    public async Task NonePlayable_ReturnsEmpty()
    {
        var svc = NewSvc();
        var c = new[] { T("A", "X", "id1") };
        var res = await svc.FilterPlayableTrackRadioCandidatesAsync(c, (t, ct) => Task.FromResult(false));
        Assert.Empty(res);
    }

    [Fact]
    public async Task Mixed_PreservesOrder()
    {
        var svc = NewSvc();
        var c = new[] { T("A", "X", "id1"), T("B", "Y", "id2"), T("C", "Z", "id3") };
        var res = await svc.FilterPlayableTrackRadioCandidatesAsync(c, (t, ct) => Task.FromResult(t.ExternalId != "id2"));
        Assert.Equal(2, res.Count);
        Assert.Equal("id1", res[0].ExternalId);
        Assert.Equal("id3", res[1].ExternalId);
    }

    [Fact]
    public async Task IsolatedFailure_DoesNotDropOthers()
    {
        var svc = NewSvc();
        var c = new[] { T("A", "X", "id1"), T("B", "Y", "id2") };
        var res = await svc.FilterPlayableTrackRadioCandidatesAsync(c, (t, ct) =>
            t.ExternalId == "id1" ? throw new Exception("boom") : Task.FromResult(true));
        Assert.Single(res);
        Assert.Equal("id2", res[0].ExternalId);
    }

    [Fact]
    public async Task Empty_ReturnsEmpty()
    {
        var svc = NewSvc();
        var res = await svc.FilterPlayableTrackRadioCandidatesAsync(Array.Empty<YouTubeCatalogTrack>(), (t, ct) => Task.FromResult(true));
        Assert.Empty(res);
    }
}
