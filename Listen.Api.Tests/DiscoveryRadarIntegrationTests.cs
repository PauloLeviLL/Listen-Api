using System.Net;
using System.Text;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class DiscoveryRadarIntegrationTests
{
    private const string SeedMbid = "11111111-1111-4111-8111-111111111111";
    private const string RadarArtistMbid1 = "22222222-2222-4222-8222-222222222222";
    private const string RadarArtistMbid2 = "33333333-3333-4333-8333-333333333333";
    private const string RecMbid1 = "00000000-0000-4000-8000-000000000001";
    private const string RecMbid2 = "00000000-0000-4000-8000-000000000002";

    private static ListenDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"radar-integration-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static YouTubeCatalogTrack MakeTrack(string id, string artist, string title, string album) =>
        new("youtube", id, title, artist, album, 240, "https://example.com/art.jpg", $"https://example.com/api/catalog/stream/youtube/{id}");

    private static CatalogArtist MakeCatalogArtist(string name, string mbid) => new()
    {
        Name = name,
        NormalizedName = name.Trim().ToLowerInvariant(),
        SearchNormalizedName = ArtistNameNormalizer.NormalizeKey(name),
        MusicBrainzArtistMbid = mbid
    };

    private static ListenBrainzRecordingMetadataDto Meta(string artist, string title, string artistMbid) => new()
    {
        Recording = new ListenBrainzRecordingDetailsDto { Name = title, LengthMilliseconds = 240_000 },
        Artist = new ListenBrainzRecordingArtistDto
        {
            Name = artist,
            Artists = [new ListenBrainzRecordingArtistCreditDto { Name = artist, ArtistMbid = artistMbid }]
        }
    };

    [Fact]
    public async Task BuildRecommendationsAsync_UsesIndependentDiscoveryRadarWithoutLeakingIntoDailyMix()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        db.CatalogArtists.Add(MakeCatalogArtist("Dream Theater", SeedMbid));
        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "seedvid0001",
            Title = "Pull Me Under",
            Artist = "Dream Theater",
            Album = "Images and Words",
            DurationSeconds = 494,
            PlayCount = 5,
            CompletedCount = 4,
            TotalListenedSeconds = 900,
            IsLiked = true,
            LastInteractedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mbHttp = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(Json("""{"tags":[{"name":"progressive metal","count":10}]}"""))))
        {
            BaseAddress = new Uri("https://musicbrainz.org/ws/2/")
        };
        var resolver = new MusicBrainzSeedArtistResolver(mbHttp, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var lb = new FakeListenBrainzClient(
            (_, _) => Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>(
            [
                new(RecMbid1, 95, 3, ["progressive metal"], "OR"),
                new(RecMbid2, 90, 2, ["progressive metal"], "OR")
            ]),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>
                {
                    [RecMbid1] = Meta("Symphony X", "Sea of Lies", RadarArtistMbid1),
                    [RecMbid2] = Meta("Haken", "Cockroach King", RadarArtistMbid2)
                }));

        var lookup = new FakeCatalogLookup((artist, title) => artist switch
        {
            "Symphony X" => MakeTrack("radarvid001", artist, title, "The Divine Wings"),
            "Haken" => MakeTrack("radarvid002", artist, title, "The Mountain"),
            _ => null
        });

        var radarService = new DiscoveryRadarService(selector, lb, lookup, cache, NullLogger<DiscoveryRadarService>.Instance);
        var youtube = new FakeYouTubeProvider(
            [MakeTrack("trendvid001", "Trending Artist", "Hot Hit", "Hot Album")]);

        var service = new RecommendationService(db, youtube, cache, NullLogger<RecommendationService>.Instance, radarService);
        var response = await service.BuildRecommendationsAsync(userId, "https://example.com");

        var daily = Assert.Single(response.Shelves, s => s.Id == "daily-mix");
        var radar = Assert.Single(response.Shelves, s => s.Id == "discovery-weekly");

        // Radar comes exclusively from DiscoveryRadarService (no generic trending Track).
        Assert.Equal(["radarvid001", "radarvid002"], radar.Tracks.Select(t => t.ExternalId));
        Assert.DoesNotContain(radar.Tracks, t => t.ExternalId == "trendvid001");

        // Daily Mix never receives candidates from DiscoveryRadarService.
        Assert.DoesNotContain(daily.Tracks, t => t.ExternalId is "radarvid001" or "radarvid002");
        Assert.Contains(daily.Tracks, t => t.ExternalId == "seedvid0001");
    }

    [Fact]
    public async Task BuildRecommendationsAsync_AppliesPerUserExposurePenaltyToRadarAndColdStartSkipsListenBrainz()
    {
        await using var db = CreateDb();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var coldUser = Guid.NewGuid();

        db.CatalogArtists.Add(MakeCatalogArtist("Opeth", SeedMbid));
        foreach (var uid in new[] { userA, userB })
        {
            db.UserTrackSignals.Add(new UserTrackSignal
            {
                UserId = uid,
                Provider = "youtube",
                ExternalId = "opethvid001",
                Title = "Windowpane",
                Artist = "Opeth",
                Album = "Damnation",
                DurationSeconds = 464,
                PlayCount = 4,
                CompletedCount = 3,
                TotalListenedSeconds = 700,
                LastInteractedAtUtc = DateTime.UtcNow
            });
        }
        // User A already saw radarvid001 recently without clicking/playing -> penalized below radarvid002.
        db.UserRecommendationExposures.Add(new UserRecommendationExposure
        {
            UserId = userA,
            Provider = "youtube",
            ExternalId = "radarvid001",
            ShelfId = "discovery-weekly",
            ShownCount = 3,
            LastShownAtUtc = DateTime.UtcNow.AddHours(-2)
        });
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mbHttp = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(Json("""{"tags":[{"name":"progressive rock","count":10}]}"""))))
        {
            BaseAddress = new Uri("https://musicbrainz.org/ws/2/")
        };
        var resolver = new MusicBrainzSeedArtistResolver(mbHttp, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var lb = new FakeListenBrainzClient(
            (_, _) => Task.FromResult<IReadOnlyList<ListenBrainzTagRadioCandidate>>(
            [
                new(RecMbid1, 95, 3, ["progressive rock"], "OR"),
                new(RecMbid2, 90, 2, ["progressive rock"], "OR")
            ]),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>
                {
                    [RecMbid1] = Meta("Katatonia", "July", RadarArtistMbid1),
                    [RecMbid2] = Meta("Anathema", "Untouchable", RadarArtistMbid2)
                }));

        var lookup = new FakeCatalogLookup((artist, title) => artist switch
        {
            "Katatonia" => MakeTrack("radarvid001", artist, title, "The Great Cold Distance"),
            "Anathema" => MakeTrack("radarvid002", artist, title, "Weather Systems"),
            _ => null
        });

        var radarService = new DiscoveryRadarService(selector, lb, lookup, cache, NullLogger<DiscoveryRadarService>.Instance);
        var youtube = new FakeYouTubeProvider([MakeTrack("coldvid0001", "Cold Artist", "Cold Song", "Cold Album")]);
        var service = new RecommendationService(db, youtube, cache, NullLogger<RecommendationService>.Instance, radarService);

        // Cold start user must NOT call ListenBrainz.
        await service.BuildRecommendationsAsync(coldUser, "https://example.com");
        Assert.Equal(0, lb.TagCalls);

        var respA = await service.BuildRecommendationsAsync(userA, "https://example.com");
        var respB = await service.BuildRecommendationsAsync(userB, "https://example.com");

        var radarA = Assert.Single(respA.Shelves, s => s.Id == "discovery-weekly");
        var radarB = Assert.Single(respB.Shelves, s => s.Id == "discovery-weekly");

        // User A gets radarvid002 first because radarvid001 is penalized by exposure;
        // User B still gets radarvid001 first from the shared pool!
        Assert.Equal("radarvid002", radarA.Tracks[0].ExternalId);
        Assert.Equal("radarvid001", radarB.Tracks[0].ExternalId);
        Assert.Equal(1, lb.TagCalls);
    }

    [Fact]
    public async Task BuildRecommendationsAsync_ReturnsEmptyRadarWithoutGenericFallbackWhenListenBrainzFails()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        db.CatalogArtists.Add(MakeCatalogArtist("Opeth", SeedMbid));
        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "opethvid001",
            Title = "Windowpane",
            Artist = "Opeth",
            Album = "Damnation",
            DurationSeconds = 464,
            PlayCount = 4,
            CompletedCount = 3,
            TotalListenedSeconds = 700,
            LastInteractedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var mbHttp = new HttpClient(new DelegateHandler((_, _) =>
            Task.FromResult(Json("""{"tags":[{"name":"doom metal","count":10}]}"""))))
        {
            BaseAddress = new Uri("https://musicbrainz.org/ws/2/")
        };
        var resolver = new MusicBrainzSeedArtistResolver(mbHttp, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var selector = new DiscoveryRadarTagSelector(db, resolver, NullLogger<DiscoveryRadarTagSelector>.Instance);

        var lb = new FakeListenBrainzClient(
            (_, _) => throw new ListenBrainzApiException("rate limited", HttpStatusCode.TooManyRequests),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>()));

        var radarService = new DiscoveryRadarService(selector, lb, new FakeCatalogLookup((_, _) => null), cache, NullLogger<DiscoveryRadarService>.Instance);
        var youtube = new FakeYouTubeProvider([MakeTrack("trendvid001", "Generic Pop", "Hit", "Pop Album")]);
        var service = new RecommendationService(db, youtube, cache, NullLogger<RecommendationService>.Instance, radarService);

        var response = await service.BuildRecommendationsAsync(userId, "https://example.com");

        var daily = Assert.Single(response.Shelves, s => s.Id == "daily-mix");
        var radar = Assert.Single(response.Shelves, s => s.Id == "discovery-weekly");

        Assert.NotEmpty(daily.Tracks);
        Assert.Empty(radar.Tracks);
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

    private sealed class FakeListenBrainzClient(
        Func<ListenBrainzTagRadioQuery, CancellationToken, Task<IReadOnlyList<ListenBrainzTagRadioCandidate>>> tagRadio,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>> metadata)
        : IListenBrainzClient
    {
        public int TagCalls { get; private set; }

        public Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(
            string seedArtistMbid,
            ListenBrainzRadioQuery? query = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ListenBrainzRadioCandidate>>([]);

        public Task<IReadOnlyList<ListenBrainzTagRadioCandidate>> GetTagRadioAsync(
            ListenBrainzTagRadioQuery query,
            CancellationToken cancellationToken = default)
        {
            TagCalls++;
            return tagRadio(query, cancellationToken);
        }

        public Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(
            IReadOnlyCollection<string> recordingMbids,
            CancellationToken cancellationToken = default) =>
            metadata(recordingMbids, cancellationToken);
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

    private sealed class FakeYouTubeProvider(IReadOnlyList<YouTubeCatalogTrack> tracks) : IYouTubeProvider
    {
        public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);

        public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(string query, string baseUrl, int limit = 25, bool officialOnly = true, CancellationToken ct = default) =>
            Task.FromResult(tracks);

        public Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(string artistName, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecommendedAlbumResponse>>([]);
    }
}
