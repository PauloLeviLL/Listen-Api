using System.Net;
using System.Text;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class DiscoveryRadarServiceTests
{
    private const string SeedMbidA = "11111111-1111-4111-8111-111111111111";
    private const string SeedMbidB = "22222222-2222-4222-8222-222222222222";
    private const string SeedMbidC = "33333333-3333-4333-8333-333333333333";

    private static string Mbid(int n) => $"00000000-0000-4000-8000-{n:000000000000}";

    private static ListenDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"discovery-radar-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static CatalogArtist MakeArtist(string name, string mbid) => new()
    {
        Name = name,
        NormalizedName = name.Trim().ToLowerInvariant(),
        SearchNormalizedName = ArtistNameNormalizer.NormalizeKey(name),
        MusicBrainzArtistMbid = mbid
    };

    private static YouTubeCatalogTrack MakeTrack(string id, string artist, string title, string album = "Album") =>
        new("youtube", id, title, artist, album, 240, "https://example.com/art.jpg", $"https://example.com/api/catalog/stream/youtube/{id}");

    private static MusicBrainzSeedArtistResolver CreateMbResolver(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        IMemoryCache cache)
    {
        var http = new HttpClient(new DelegateHandler((req, _) => Task.FromResult(respond(req))))
        {
            BaseAddress = new Uri("https://musicbrainz.org/ws/2/")
        };
        return new MusicBrainzSeedArtistResolver(
            http,
            cache,
            new MusicBrainzRequestGate(),
            NullLogger<MusicBrainzSeedArtistResolver>.Instance);
    }

    private sealed class FakeListenBrainzClient(
        Func<ListenBrainzTagRadioQuery, CancellationToken, Task<IReadOnlyList<ListenBrainzTagRadioCandidate>>> tagRadio,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>> metadata)
        : IListenBrainzClient
    {
        public List<ListenBrainzTagRadioQuery> TagQueries { get; } = [];
        public List<IReadOnlyCollection<string>> MetadataBatches { get; } = [];

        public Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(
            string seedArtistMbid,
            ListenBrainzRadioQuery? query = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ListenBrainzRadioCandidate>>([]);

        public Task<IReadOnlyList<ListenBrainzTagRadioCandidate>> GetTagRadioAsync(
            ListenBrainzTagRadioQuery query,
            CancellationToken cancellationToken = default)
        {
            TagQueries.Add(query);
            return tagRadio(query, cancellationToken);
        }

        public Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(
            IReadOnlyCollection<string> recordingMbids,
            CancellationToken cancellationToken = default)
        {
            MetadataBatches.Add(recordingMbids.ToArray());
            return metadata(recordingMbids, cancellationToken);
        }
    }

    private sealed class FakeCatalogLookup(Func<string, string, YouTubeCatalogTrack?> resolve) : ITrackRadioCatalogLookup
    {
        public Task<YouTubeCatalogTrack?> FindPlayableMatchAsync(
            string artist,
            string title,
            long? lengthMs,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(resolve(artist, title));

        public Task<IReadOnlyList<TrackRadioDiscoveryCandidate>> FindFallbackCandidatesAsync(
            Guid userId,
            YouTubeCatalogTrack seed,
            string seedArtistName,
            IReadOnlySet<string> excludedIdentifiers,
            int limit,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TrackRadioDiscoveryCandidate>>([]);

        public Task<YouTubeCatalogTrack?> FindSeedMetadataAsync(
            string provider,
            string externalId,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);
    }

    private static ListenBrainzRecordingMetadataDto Meta(string artist, string title, string? artistMbid = null) => new()
    {
        Recording = new ListenBrainzRecordingDetailsDto { Name = title, LengthMilliseconds = 240_000 },
        Artist = new ListenBrainzRecordingArtistDto
        {
            Name = artist,
            Artists = [new ListenBrainzRecordingArtistCreditDto { Name = artist, ArtistMbid = artistMbid }]
        }
    };

    [Fact]
    public async Task DiscoverAsync_QueriesTagsIndependentlyRoundRobinsAndCapsPerTagArtistAndAlbum()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Seed Artist", SeedMbidA));
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mb = CreateMbResolver(_ => Json("""
            {"tags":[{"name":"tag-a","count":10},{"name":"tag-b","count":9},{"name":"tag-c","count":8}]}
            """), cache);
        var selector = new DiscoveryRadarTagSelector(db, mb, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var metadataMap = new Dictionary<string, ListenBrainzRecordingMetadataDto>(StringComparer.OrdinalIgnoreCase);
        var tracksMap = new Dictionary<string, YouTubeCatalogTrack>(StringComparer.OrdinalIgnoreCase);

        void Add(int n, string artist, string title, string album, string id)
        {
            var mbid = Mbid(n);
            metadataMap[mbid] = Meta(artist, title, Mbid(1000 + n));
            tracksMap[$"{artist}::{title}"] = MakeTrack(id, artist, title, album);
        }

        // 6 candidates in tag-a (should cap at 4, and duplicate album / artist skipped)
        Add(1, "Artist 1", "Song 1", "Alb 1", "aaaaaaaaaa1");
        Add(2, "Artist 1", "Song 1 dup artist", "Alb 2", "aaaaaaaaaa2");
        Add(3, "Artist 2", "Song 2", "Alb 2", "aaaaaaaaaa3");
        Add(4, "Artist 3", "Song 3", "Alb 3", "aaaaaaaaaa4");
        Add(5, "Artist 4", "Song 4", "Alb 4", "aaaaaaaaaa5");
        Add(6, "Artist 5", "Song 5", "Alb 5", "aaaaaaaaaa6");
        Add(7, "Artist 6", "Song 6", "Alb 6", "aaaaaaaaaa7");
        // tag-b
        Add(8, "Artist 7", "Song 7", "Alb 7", "bbbbbbbbbb1");
        Add(9, "Artist 8", "Song 8", "Alb 8", "bbbbbbbbbb2");
        // tag-c (includes same MBID as tag-a #1 to verify deduplication)
        Add(10, "Artist 9", "Song 9", "Alb 9", "cccccccccc1");

        var lb = new FakeListenBrainzClient(
            (q, _) => Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>(q.Tags[0] switch
            {
                "tag-a" => [
                    new(Mbid(1), 95, 3, ["tag-a"], "OR"),
                    new(Mbid(2), 94, 3, ["tag-a"], "OR"),
                    new(Mbid(3), 93, 3, ["tag-a"], "OR"),
                    new(Mbid(4), 92, 3, ["tag-a"], "OR"),
                    new(Mbid(5), 91, 3, ["tag-a"], "OR"),
                    new(Mbid(6), 90, 3, ["tag-a"], "OR"),
                    new(Mbid(7), 89, 3, ["tag-a"], "OR")
                ],
                "tag-b" => [
                    new(Mbid(8), 90, 2, ["tag-b"], "OR"),
                    new(Mbid(9), 85, 2, ["tag-b"], "OR")
                ],
                _ => [
                    new(Mbid(1), 50, 1, ["tag-c"], "OR"),
                    new(Mbid(10), 80, 1, ["tag-c"], "OR")
                ]
            }),
            (mbids, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                mbids.Where(metadataMap.ContainsKey).ToDictionary(m => m, m => metadataMap[m], StringComparer.OrdinalIgnoreCase)));

        var service = new DiscoveryRadarService(
            selector,
            lb,
            new FakeCatalogLookup((a, t) => tracksMap.GetValueOrDefault($"{a}::{t}")),
            cache,
            NullLogger<DiscoveryRadarService>.Instance);

        var result = await service.DiscoverAsync(
            new Dictionary<string, double> { ["Seed Artist"] = 10.0 },
            "https://example.com",
            limit: 12,
            nowUtc: new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal("listenbrainz-tag-radio", result.Reason);
        Assert.False(result.TemporarilyUnavailable);
        Assert.Equal(3, lb.TagQueries.Count);
        Assert.All(lb.TagQueries, q =>
        {
            Assert.Equal(20, q.PopularityBegin);
            Assert.Equal(90, q.PopularityEnd);
            Assert.Equal(25, q.Count);
        });
        // First round picks one from each tag (round-robin).
        Assert.Equal(["tag-a", "tag-b", "tag-c"], result.Candidates.Take(3).Select(c => c.SourceTag));
        // Capped at 4 per tag, 1 per artist, 1 per album, no artificial padding (< 12).
        Assert.True(result.Candidates.Count < 12);
        Assert.All(result.Candidates.GroupBy(c => c.SourceTag), g => Assert.True(g.Count() <= DiscoveryRadarService.MaxPerTag));
        Assert.All(result.Candidates.GroupBy(c => c.Track.Artist), g => Assert.Single(g));
        Assert.Equal(result.Candidates.Count, result.Candidates.Select(c => c.RecordingMbid).Distinct().Count());
        // Duplicate Artist 1 track excluded.
        Assert.Single(result.Candidates, c => c.Track.Artist == "Artist 1");
    }

    [Fact]
    public async Task DiscoverAsync_ExcludesSeedArtistsAndContinuesWhenOneTagFails()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Dream Theater", SeedMbidA));
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mb = CreateMbResolver(_ => Json("""{"tags":[{"name":"prog-metal","count":10},{"name":"prog-rock","count":9}]}"""), cache);
        var selector = new DiscoveryRadarTagSelector(db, mb, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var lb = new FakeListenBrainzClient(
            (q, _) => q.Tags[0] == "prog-metal"
                ? throw new ListenBrainzApiException("rate limited", HttpStatusCode.TooManyRequests)
                : Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>([
                    new(Mbid(1), 90, 2, ["prog-rock"], "OR"),
                    new(Mbid(2), 85, 2, ["prog-rock"], "OR")
                ]),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>
                {
                    [Mbid(1)] = Meta("Dream Theater", "Pull Me Under", SeedMbidA),
                    [Mbid(2)] = Meta("Porcupine Tree", "Trains", SeedMbidB)
                }));

        var service = new DiscoveryRadarService(
            selector,
            lb,
            new FakeCatalogLookup((a, t) => MakeTrack(a == "Dream Theater" ? "ddddddddddd" : "ppppppppppp", a, t, $"Alb {t}")),
            cache,
            NullLogger<DiscoveryRadarService>.Instance);

        var result = await service.DiscoverAsync(
            new Dictionary<string, double> { ["Dream Theater"] = 10.0 },
            "https://example.com");

        Assert.False(result.TemporarilyUnavailable);
        Assert.Equal(1, result.Diagnostics.TagsFailed);
        Assert.Equal(1, result.Diagnostics.TagsSucceeded);
        var single = Assert.Single(result.Candidates);
        Assert.Equal("Porcupine Tree", single.Track.Artist);
    }

    [Fact]
    public async Task DiscoverAsync_CachesByTagSignatureAndTimeBucketAndDoesNotLongCacheFailures()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Opeth", SeedMbidA));
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mb = CreateMbResolver(_ => Json("""{"tags":[{"name":"progressive metal","count":10}]}"""), cache);
        var selector = new DiscoveryRadarTagSelector(db, mb, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var tagCalls = 0;
        var lb = new FakeListenBrainzClient(
            (_, _) =>
            {
                tagCalls++;
                return Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>([new(Mbid(1), 90, 2, ["progressive metal"], "OR")]);
            },
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto> { [Mbid(1)] = Meta("Katatonia", "July", SeedMbidC) }));

        var service = new DiscoveryRadarService(
            selector,
            lb,
            new FakeCatalogLookup((a, t) => MakeTrack("aaaaaaaaaaa", a, t, "The Great Cold Distance")),
            cache,
            NullLogger<DiscoveryRadarService>.Instance);

        var bucket1 = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var bucket1Later = bucket1.AddHours(2);
        var bucket2 = bucket1.AddHours(6);

        var r1 = await service.DiscoverAsync(new Dictionary<string, double> { ["Opeth"] = 10.0 }, "https://example.com", nowUtc: bucket1);
        var r2 = await service.DiscoverAsync(new Dictionary<string, double> { ["Opeth"] = 10.0 }, "https://example.com", nowUtc: bucket1Later);
        var r3 = await service.DiscoverAsync(new Dictionary<string, double> { ["Opeth"] = 10.0 }, "https://example.com", nowUtc: bucket2);

        Assert.False(r1.CacheHit);
        Assert.True(r2.CacheHit);
        Assert.False(r3.CacheHit);
        Assert.Equal(2, tagCalls);

        // Cache keys do not collide with recommendations or ListenBrainz client cache keys.
        var sig = DiscoveryRadarService.BuildTagSignature(["progressive metal"]);
        var okKey = DiscoveryRadarService.BuildSuccessCacheKey(sig, DiscoveryRadarService.GetTimeBucket(bucket1));
        var degKey = DiscoveryRadarService.BuildDegradedCacheKey(sig, DiscoveryRadarService.GetTimeBucket(bucket1));
        Assert.StartsWith("discovery-radar:v2:ok:", okKey, StringComparison.Ordinal);
        Assert.StartsWith("discovery-radar:v2:degraded:", degKey, StringComparison.Ordinal);
        Assert.NotEqual(okKey, degKey);
    }

    [Theory]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("timeout")]
    public async Task DiscoverAsync_ReportsTemporarilyUnavailableAndUsesDegradedKeyOnly(string mode)
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Opeth", SeedMbidA));
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mb = CreateMbResolver(_ => Json("""{"tags":[{"name":"doom metal","count":10}]}"""), cache);
        var selector = new DiscoveryRadarTagSelector(db, mb, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var lb = new FakeListenBrainzClient(
            (_, _) => mode switch
            {
                "429" => throw new ListenBrainzApiException("429", HttpStatusCode.TooManyRequests),
                "500" => throw new ListenBrainzApiException("500", HttpStatusCode.InternalServerError),
                _ => throw new ListenBrainzTimeoutException("timeout")
            },
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>()));

        var service = new DiscoveryRadarService(
            selector,
            lb,
            new FakeCatalogLookup((_, _) => null),
            cache,
            NullLogger<DiscoveryRadarService>.Instance);

        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var result = await service.DiscoverAsync(new Dictionary<string, double> { ["Opeth"] = 10.0 }, "https://example.com", nowUtc: now);

        Assert.True(result.TemporarilyUnavailable);
        Assert.Equal("listenbrainz-tags-temporarily-unavailable", result.Reason);
        Assert.Empty(result.Candidates);

        var sig = DiscoveryRadarService.BuildTagSignature(["doom metal"]);
        var bucket = DiscoveryRadarService.GetTimeBucket(now);
        Assert.False(cache.TryGetValue(DiscoveryRadarService.BuildSuccessCacheKey(sig, bucket), out _));
        Assert.True(cache.TryGetValue(DiscoveryRadarService.BuildDegradedCacheKey(sig, bucket), out _));
    }

    [Fact]
    public async Task DiscoverAsync_PropagatesCancellation()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Opeth", SeedMbidA));
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mb = CreateMbResolver(_ => Json("""{"tags":[{"name":"rock","count":10}]}"""), cache);
        var selector = new DiscoveryRadarTagSelector(db, mb, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var lb = new FakeListenBrainzClient(
            (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>([]);
            },
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>()));

        var service = new DiscoveryRadarService(
            selector,
            lb,
            new FakeCatalogLookup((_, _) => null),
            cache,
            NullLogger<DiscoveryRadarService>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DiscoverAsync(new Dictionary<string, double> { ["Opeth"] = 10.0 }, "https://example.com", cancellationToken: cts.Token));
    }

    [Fact]
    public async Task DiscoverPoolAsync_ReturnsMoreThanSixteenCandidatesAllowsSameArtistAndIsolatesUserExclusions()
    {
        await using var db = CreateDb();
        db.CatalogArtists.Add(MakeArtist("Seed Artist", SeedMbidA));
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mb = CreateMbResolver(_ => Json("""
            {"tags":[
                {"name":"tag-1","count":10},
                {"name":"tag-2","count":9},
                {"name":"tag-3","count":8},
                {"name":"tag-4","count":7}
            ]}
            """), cache);
        var selector = new DiscoveryRadarTagSelector(db, mb, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var metadataMap = new Dictionary<string, ListenBrainzRecordingMetadataDto>(StringComparer.OrdinalIgnoreCase);
        var tracksMap = new Dictionary<string, YouTubeCatalogTrack>(StringComparer.OrdinalIgnoreCase);
        var byTag = new Dictionary<string, List<ListenBrainzTagRadioCandidate>>(StringComparer.OrdinalIgnoreCase)
        {
            ["tag-1"] = [],
            ["tag-2"] = [],
            ["tag-3"] = [],
            ["tag-4"] = []
        };

        var seq = 1;
        foreach (var tag in byTag.Keys.ToArray())
        {
            for (var i = 1; i <= 6; i++)
            {
                var mbid = Mbid(seq);
                // Intentionally repeat "Shared Artist" / "Shared Album" on items 1 and 2 of tag-1.
                var artist = tag == "tag-1" && i <= 2 ? "Shared Artist" : $"Artist {seq}";
                var album = tag == "tag-1" && i <= 2 ? "Shared Album" : $"Album {seq}";
                var title = $"Track {seq}";
                var ytId = $"vid{seq:00000000}";
                metadataMap[mbid] = Meta(artist, title, Mbid(1000 + seq));
                tracksMap[$"{artist}::{title}"] = MakeTrack(ytId, artist, title, album);
                byTag[tag].Add(new ListenBrainzTagRadioCandidate(mbid, 100 - i, 2, [tag], "OR"));
                seq++;
            }
        }

        var lb = new FakeListenBrainzClient(
            (q, _) => Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>(byTag[q.Tags[0]]),
            (mbids, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                mbids.Where(metadataMap.ContainsKey).ToDictionary(m => m, m => metadataMap[m], StringComparer.OrdinalIgnoreCase)));

        var service = new DiscoveryRadarService(
            selector,
            lb,
            new FakeCatalogLookup((a, t) => tracksMap.GetValueOrDefault($"{a}::{t}")),
            cache,
            NullLogger<DiscoveryRadarService>.Instance);

        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var userAExclusions = new DiscoveryRadarExclusions(
            IdentityKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "youtube:vid00000001" });

        var poolA = await service.DiscoverPoolAsync(
            new Dictionary<string, double> { ["Seed Artist"] = 10.0 },
            "https://example.com",
            exclusions: userAExclusions,
            nowUtc: now);
        var poolB = await service.DiscoverPoolAsync(
            new Dictionary<string, double> { ["Seed Artist"] = 10.0 },
            "https://example.com",
            nowUtc: now);

        Assert.False(poolA.CacheHit);
        Assert.True(poolB.CacheHit);
        Assert.Equal(23, poolA.Candidates.Count);
        Assert.Equal(24, poolB.Candidates.Count);
        Assert.DoesNotContain(poolA.Candidates, c => c.Track.ExternalId == "vid00000001");
        Assert.Contains(poolB.Candidates, c => c.Track.ExternalId == "vid00000001");
        Assert.All(poolB.Candidates.GroupBy(c => c.SourceTag), g => Assert.Equal(6, g.Count()));
        Assert.Equal(2, poolB.Candidates.Count(c => c.Track.Artist == "Shared Artist"));
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            callback(request, cancellationToken);
    }
}
