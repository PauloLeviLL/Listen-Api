using System.Net;
using System.Text;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class DiscoveryRadarTagSelectorTests
{
    private const string MbidA = "11111111-1111-4111-8111-111111111111";
    private const string MbidB = "22222222-2222-4222-8222-222222222222";
    private const string MbidC = "33333333-3333-4333-8333-333333333333";
    private const string MbidD = "44444444-4444-4444-8444-444444444444";
    private const string MbidE = "55555555-5555-4555-8555-555555555555";

    private static ListenDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"radar-tags-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static CatalogArtist MakeArtist(string name, string? mbid) => new()
    {
        Name = name,
        NormalizedName = name.Trim().ToLowerInvariant(),
        SearchNormalizedName = ArtistNameNormalizer.NormalizeKey(name),
        MusicBrainzArtistMbid = mbid
    };

    private static MusicBrainzSeedArtistResolver CreateResolver(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        IMemoryCache? cache = null)
    {
        var http = new HttpClient(new DelegateHandler(respond))
        {
            BaseAddress = new Uri("https://musicbrainz.org/ws/2/")
        };
        return new MusicBrainzSeedArtistResolver(
            http,
            cache ?? new MemoryCache(new MemoryCacheOptions()),
            new MusicBrainzRequestGate(),
            NullLogger<MusicBrainzSeedArtistResolver>.Instance);
    }

    [Fact]
    public async Task SelectTagsAsync_PicksTopFourPositiveArtistsWithMbidAndSkipsArtistsWithoutMbid()
    {
        await using var db = CreateDb();
        db.CatalogArtists.AddRange(
            MakeArtist("No Mbid Top", null),
            MakeArtist("Artist A", MbidA),
            MakeArtist("Artist B", MbidB),
            MakeArtist("Artist C", MbidC),
            MakeArtist("Artist D", MbidD),
            MakeArtist("Artist E", MbidE));
        await db.SaveChangesAsync();

        var requestedMbids = new List<string>();
        var resolver = CreateResolver(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            requestedMbids.Add(path);
            return Json("""{"tags":[{"name":"rock","count":5}]}""");
        });
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var result = await selector.SelectTagsAsync(new Dictionary<string, double>
        {
            ["No Mbid Top"] = 100.0,
            ["Artist A"] = 40.0,
            ["Artist B"] = 30.0,
            ["Artist C"] = 20.0,
            ["Artist D"] = 10.0,
            ["Artist E"] = 5.0,
            ["Negative Artist"] = -15.0
        });

        Assert.Equal([MbidA, MbidB, MbidC, MbidD], result.SeedArtists.Select(a => a.MusicBrainzArtistMbid));
        Assert.Equal(4, requestedMbids.Count);
        Assert.DoesNotContain(requestedMbids, p => p.Contains(MbidE, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SelectTagsAsync_AggregatesSharedTagsWithDeterministicAffinityWeightingAndCapsAtFour()
    {
        await using var db = CreateDb();
        db.CatalogArtists.AddRange(
            MakeArtist("Dream Theater", MbidA),
            MakeArtist("Opeth", MbidB),
            MakeArtist("Porcupine Tree", MbidC));
        await db.SaveChangesAsync();

        var resolver = CreateResolver(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains(MbidA, StringComparison.OrdinalIgnoreCase))
                return Json("""{"tags":[{"name":"progressive metal","count":10},{"name":"prog rock","count":8},{"name":"metal","count":7},{"name":"symphonic","count":6},{"name":"hard rock","count":5}]}""");
            if (path.Contains(MbidB, StringComparison.OrdinalIgnoreCase))
                return Json("""{"tags":[{"name":"progressive metal","count":10},{"name":"death metal","count":9},{"name":"prog rock","count":6}]}""");
            return Json("""{"tags":[{"name":"progressive rock","count":10},{"name":"prog rock","count":9},{"name":"art rock","count":7}]}""");
        });
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var result = await selector.SelectTagsAsync(new Dictionary<string, double>
        {
            ["Dream Theater"] = 10.0,
            ["Opeth"] = 8.0,
            ["Porcupine Tree"] = 6.0
        });

        Assert.Equal(4, result.Tags.Count);
        // "prog rock" appears across all 3 seed artists and "progressive metal" across the top 2.
        Assert.Equal("prog rock", result.Tags[0].Tag);
        Assert.Equal(3, result.Tags[0].ArtistCount);
        Assert.Equal("progressive metal", result.Tags[1].Tag);
        Assert.Equal(2, result.Tags[1].ArtistCount);
    }

    [Fact]
    public async Task SelectTagsAsync_DiscardsEmptyInvalidAndNonMusicalMetadataTags()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Radiohead", MbidA));
        await db.SaveChangesAsync();

        var resolver = CreateResolver(_ => Json("""
            {"tags":[
                {"name":"  ","count":50},
                {"name":"a","count":40},
                {"name":"1234","count":35},
                {"name":"seen live","count":30},
                {"name":"favorites","count":25},
                {"name":"spotify","count":20},
                {"name":"alternative rock","count":10},
                {"name":"art rock","count":8}
            ]}
            """));
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var result = await selector.SelectTagsAsync(new Dictionary<string, double> { ["Radiohead"] = 10.0 });

        Assert.Equal(["alternative rock", "art rock"], result.TagNames);
    }

    [Fact]
    public async Task SelectTagsAsync_ReturnsEmptyWhenNoEligibleArtistsOrMbidsExist()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Local Artist", null));
        await db.SaveChangesAsync();

        var httpCalls = 0;
        var resolver = CreateResolver(_ =>
        {
            httpCalls++;
            return Json("""{"tags":[{"name":"rock","count":5}]}""");
        });
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var emptyInput = await selector.SelectTagsAsync(new Dictionary<string, double>());
        var onlyNegative = await selector.SelectTagsAsync(new Dictionary<string, double> { ["Local Artist"] = 0.0 });
        var noMbid = await selector.SelectTagsAsync(new Dictionary<string, double> { ["Local Artist"] = 10.0 });

        Assert.Empty(emptyInput.SeedArtists);
        Assert.Empty(emptyInput.Tags);
        Assert.Empty(onlyNegative.Tags);
        Assert.Empty(noMbid.SeedArtists);
        Assert.Empty(noMbid.Tags);
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task SelectTagsAsync_ContinuesWhenOneArtistTagLookupFails()
    {
        await using var db = CreateDb();
        db.CatalogArtists.AddRange(
            MakeArtist("Failing Artist", MbidA),
            MakeArtist("Healthy Artist", MbidB));
        await db.SaveChangesAsync();

        var resolver = CreateResolver(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains(MbidA, StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return Json("""{"tags":[{"name":"post-rock","count":9},{"name":"ambient","count":6}]}""");
        });
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var result = await selector.SelectTagsAsync(new Dictionary<string, double>
        {
            ["Failing Artist"] = 20.0,
            ["Healthy Artist"] = 10.0
        });

        Assert.Equal(2, result.SeedArtists.Count);
        Assert.Equal(["post-rock", "ambient"], result.TagNames);
    }

    [Fact]
    public async Task SelectTagsAsync_IsDeterministicForIdenticalInputsRegardlessOfDictionaryOrder()
    {
        await using var db = CreateDb();
        db.CatalogArtists.AddRange(
            MakeArtist("Alpha", MbidA),
            MakeArtist("Beta", MbidB));
        await db.SaveChangesAsync();

        var resolver = CreateResolver(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains(MbidA, StringComparison.OrdinalIgnoreCase))
                return Json("""{"tags":[{"name":"indie rock","count":5},{"name":"shoegaze","count":5}]}""");
            return Json("""{"tags":[{"name":"dream pop","count":5},{"name":"indie rock","count":5}]}""");
        });
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var result1 = await selector.SelectTagsAsync(new Dictionary<string, double>
        {
            ["Alpha"] = 10.0,
            ["Beta"] = 10.0
        });
        var result2 = await selector.SelectTagsAsync(new Dictionary<string, double>
        {
            ["Beta"] = 10.0,
            ["Alpha"] = 10.0
        });

        Assert.Equal(result1.SeedArtists.Select(a => a.MusicBrainzArtistMbid), result2.SeedArtists.Select(a => a.MusicBrainzArtistMbid));
        Assert.Equal(result1.TagNames, result2.TagNames);
    }

    [Fact]
    public async Task SelectTagsAsync_DownWeightsBroadTagsWhenSpecificTagsExistWithoutPenalizingSubgenres()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Dream Theater", MbidA));
        await db.SaveChangesAsync();

        var resolver = CreateResolver(_ => Json("""
            {"tags":[
                {"name":"rock","count":10},
                {"name":"progressive metal","count":9},
                {"name":"metal","count":8}
            ]}
            """));
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var result = await selector.SelectTagsAsync(new Dictionary<string, double> { ["Dream Theater"] = 10.0 });

        // "progressive metal" must NOT be penalized for containing "metal" (rank 1 -> 10 * 0.95 * 1.0 = 9.5).
        // "rock" IS broad (rank 0 -> 10 * 1.0 * 0.65 = 6.5).
        // "metal" IS broad (rank 2 -> 10 * 0.90 * 0.65 = 5.85).
        Assert.Equal(["progressive metal", "rock", "metal"], result.TagNames);
        Assert.Equal(9.5, result.Tags[0].Score, 6);
        Assert.Equal(6.5, result.Tags[1].Score, 6);
        Assert.Equal(5.85, result.Tags[2].Score, 6);
    }

    [Fact]
    public async Task SelectTagsAsync_PreservesBroadTagsAtFullWeightWhenNoSpecificTagsExist()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Classic Band", MbidA));
        await db.SaveChangesAsync();

        var resolver = CreateResolver(_ => Json("""
            {"tags":[{"name":"rock","count":10}]}
            """));
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var result = await selector.SelectTagsAsync(new Dictionary<string, double> { ["Classic Band"] = 10.0 });

        var single = Assert.Single(result.Tags);
        Assert.Equal("rock", single.Tag);
        Assert.Equal(10.0, single.Score, 6);
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(callback(request));
    }
}
