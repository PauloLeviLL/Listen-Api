using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class TrackRadioDefinitiveTests
{
    private const string SeedMbid = "11111111-1111-1111-1111-111111111111";
    private const string RelatedMbidA = "22222222-2222-2222-2222-222222222222";
    private const string RelatedMbidB = "33333333-3333-3333-3333-333333333333";
    private const string RecordingA = "44444444-4444-4444-4444-444444444444";
    private const string RecordingB = "55555555-5555-5555-5555-555555555555";

    private static ListenDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    private static YouTubeCatalogTrack Track(string id, string artist, string title, int duration = 200) =>
        new("youtube", id, title, artist, "Album", duration, "", $"https://api/api/catalog/stream/{id}");

    [Fact]
    public async Task ListenBrainzAvailableAndYoutubeUnavailable_ResolvesFromLocalCatalog()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist { Name = "North Star", NormalizedName = "northstar" };
        var trackItem = new CatalogTrackItem
        {
            ArtistId = artist.Id,
            Artist = artist,
            Title = "Signal Fire",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("North Star", "Signal Fire"),
            DurationSeconds = 210
        };
        var source = new CatalogTrackSource
        {
            TrackId = trackItem.Id,
            Track = trackItem,
            Provider = "youtube",
            ProviderTrackId = "vidSignal01",
            TrustLevel = OfficialTrustLevel.ConfirmedOfficial
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(trackItem);
        db.CatalogTrackSources.Add(source);
        await db.SaveChangesAsync();

        var client = new StubListenBrainzClient
        {
            Candidates = [new ListenBrainzRadioCandidate(RecordingA, RelatedMbidA, "North Star", 500, SeedMbid, "listenbrainz-lb-radio")],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [RecordingA] = new ListenBrainzRecordingMetadataDto
                {
                    Recording = new ListenBrainzRecordingDetailsDto { Name = "Signal Fire", LengthMilliseconds = 210_000 },
                    Artist = new ListenBrainzRecordingArtistDto
                    {
                        Name = "North Star",
                        Artists = [new ListenBrainzRecordingArtistCreditDto { ArtistMbid = RelatedMbidA, Name = "North Star" }]
                    }
                }
            }
        };

        var youtube = new StubYouTubeProvider { AlwaysThrowRateLimit = true };
        var discovery = new ListenBrainzTrackRadioDiscovery(
            client,
            youtube,
            new TrackRadioDiscoverySessionStore(TimeProvider.System),
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<ListenBrainzTrackRadioDiscovery>.Instance,
            new EfTrackRadioCatalogLookup(db));

        var result = await discovery.DiscoverAsync(Guid.NewGuid(), Guid.NewGuid().ToString("D"), SeedMbid, "https://api");

        Assert.Single(result.Candidates);
        Assert.Equal("vidSignal01", result.Candidates[0].Track.ExternalId);
        Assert.False(result.TemporarilyUnavailable);
        Assert.Equal(0, youtube.SearchCalls);
    }

    [Fact]
    public async Task MissingSeedMbidOrMusicBrainzUnavailable_UsesCatalogFallbackWithoutInventingIds()
    {
        await using var db = NewDb();
        var userId = Guid.NewGuid();
        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "validVid001",
            Title = "Real Liked Track",
            Artist = "Real Artist",
            Album = "Album",
            DurationSeconds = 190,
            IsLiked = true,
            PlayCount = 3,
            CompletedCount = 3
        });
        await db.SaveChangesAsync();

        var pipeline = new TrackRadioDiscoveryPipeline(
            new StubRadioSource(),
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            new EfTrackRadioCatalogLookup(db));

        var result = await pipeline.DiscoverAsync(
            userId,
            Guid.NewGuid().ToString("D"),
            Track("seedVid0001", "Seed Artist", "Seed Song"),
            "Seed Artist",
            seedArtistMbid: null,
            "https://api",
            20,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Single(result.Candidates);
        Assert.Equal("validVid001", result.Candidates[0].Track.ExternalId);
        Assert.Equal(TrackRadioCandidateSource.CatalogFallback, result.Candidates[0].Source);
    }

    [Fact]
    public async Task ListenBrainzWithoutCandidates_AndCatalogEmpty_ReturnsEmptyWithoutError()
    {
        await using var db = NewDb();
        var pipeline = new TrackRadioDiscoveryPipeline(
            new StubRadioSource(),
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            new EfTrackRadioCatalogLookup(db));

        var result = await pipeline.DiscoverAsync(
            Guid.NewGuid(),
            Guid.NewGuid().ToString("D"),
            Track("seedVid0001", "Seed Artist", "Seed Song"),
            "Seed Artist",
            SeedMbid,
            "https://api",
            20,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Empty(result.Candidates);
        Assert.False(result.TemporarilyUnavailable);
    }

    [Fact]
    public async Task CandidatesWithoutMbidOrWithoutPlaybackResolution_AreDiscardedIndividually()
    {
        var client = new StubListenBrainzClient
        {
            Candidates =
            [
                new ListenBrainzRadioCandidate("not-a-guid", RelatedMbidA, "Artist A", 10, SeedMbid, "listenbrainz-lb-radio"),
                new ListenBrainzRadioCandidate(RecordingA, RelatedMbidA, "Artist A", 10, SeedMbid, "listenbrainz-lb-radio"),
                new ListenBrainzRadioCandidate(RecordingB, RelatedMbidB, "Artist B", 10, SeedMbid, "listenbrainz-lb-radio")
            ],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [RecordingA] = new ListenBrainzRecordingMetadataDto
                {
                    Recording = new ListenBrainzRecordingDetailsDto { Name = "Unresolvable", LengthMilliseconds = 200_000 },
                    Artist = new ListenBrainzRecordingArtistDto
                    {
                        Name = "Artist A",
                        Artists = [new ListenBrainzRecordingArtistCreditDto { ArtistMbid = RelatedMbidA, Name = "Artist A" }]
                    }
                },
                [RecordingB] = new ListenBrainzRecordingMetadataDto
                {
                    Recording = new ListenBrainzRecordingDetailsDto { Name = "Playable", LengthMilliseconds = 200_000 },
                    Artist = new ListenBrainzRecordingArtistDto
                    {
                        Name = "Artist B",
                        Artists = [new ListenBrainzRecordingArtistCreditDto { ArtistMbid = RelatedMbidB, Name = "Artist B" }]
                    }
                }
            }
        };
        var youtube = new StubYouTubeProvider
        {
            Results = [Track("vidPlayable1", "Artist B", "Playable", 200)]
        };

        var discovery = new ListenBrainzTrackRadioDiscovery(
            client,
            youtube,
            new TrackRadioDiscoverySessionStore(TimeProvider.System),
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<ListenBrainzTrackRadioDiscovery>.Instance);

        var result = await discovery.DiscoverAsync(Guid.NewGuid(), Guid.NewGuid().ToString("D"), SeedMbid, "https://api");

        Assert.Single(result.Candidates);
        Assert.Equal("vidPlayable1", result.Candidates[0].Track.ExternalId);
    }

    [Fact]
    public async Task PrimarySourceFailing_PreservesFallbackResultsFromSecondarySource()
    {
        await using var db = NewDb();
        var userId = Guid.NewGuid();
        db.UserTrackSignals.Add(new UserTrackSignal
        {
            UserId = userId,
            Provider = "youtube",
            ExternalId = "fallback001",
            Title = "Fallback Track",
            Artist = "Other Artist",
            Album = "Album",
            DurationSeconds = 200,
            IsLiked = true,
            CompletedCount = 2
        });
        await db.SaveChangesAsync();

        var pipeline = new TrackRadioDiscoveryPipeline(
            new StubRadioSource { Failure = new ListenBrainzApiException("timeout") },
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            new EfTrackRadioCatalogLookup(db));

        var result = await pipeline.DiscoverAsync(
            userId,
            Guid.NewGuid().ToString("D"),
            Track("seedVid0001", "Seed Artist", "Seed Song"),
            "Seed Artist",
            SeedMbid,
            "https://api",
            20,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Single(result.Candidates);
        Assert.True(result.TemporarilyUnavailable);
        Assert.Equal("fallback001", result.Candidates[0].Track.ExternalId);
    }

    [Fact]
    public async Task RateLimitWithRetryAfter_RecoversOnSubsequentAttemptWithoutExhaustingSeed()
    {
        var client = new StubListenBrainzClient
        {
            Candidates = [new ListenBrainzRadioCandidate(RecordingA, RelatedMbidA, "Artist A", 10, SeedMbid, "listenbrainz-lb-radio")],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [RecordingA] = new ListenBrainzRecordingMetadataDto
                {
                    Recording = new ListenBrainzRecordingDetailsDto { Name = "Recovered Song", LengthMilliseconds = 200_000 },
                    Artist = new ListenBrainzRecordingArtistDto
                    {
                        Name = "Artist A",
                        Artists = [new ListenBrainzRecordingArtistCreditDto { ArtistMbid = RelatedMbidA, Name = "Artist A" }]
                    }
                }
            }
        };
        var youtube = new StubYouTubeProvider
        {
            AlwaysThrowRateLimit = true,
            RetryAfter = TimeSpan.FromSeconds(15),
            Results = [Track("vidRecover1", "Artist A", "Recovered Song", 200)]
        };

        var discovery = new ListenBrainzTrackRadioDiscovery(
            client,
            youtube,
            new TrackRadioDiscoverySessionStore(TimeProvider.System),
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<ListenBrainzTrackRadioDiscovery>.Instance);

        var sessionId = Guid.NewGuid().ToString("D");
        var userId = Guid.NewGuid();
        var first = await discovery.DiscoverAsync(userId, sessionId, SeedMbid, "https://api");
        Assert.Empty(first.Candidates);
        Assert.True(first.TemporarilyUnavailable);
        Assert.Equal(TimeSpan.FromSeconds(15), first.RetryAfter);

        youtube.AlwaysThrowRateLimit = false;
        var second = await discovery.DiscoverAsync(userId, sessionId, SeedMbid, "https://api");
        Assert.Single(second.Candidates);
        Assert.False(second.TemporarilyUnavailable);
        Assert.Equal("vidRecover1", second.Candidates[0].Track.ExternalId);
    }

    [Fact]
    public async Task RankingPersonalizesWithRealSignals_ExcludesSkippedAndPreservesDiversity()
    {
        await using var db = NewDb();
        var svc = new RecommendationService(
            db,
            new FakeYouTubeProvider(),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<RecommendationService>.Instance);

        var seed = Track("seedVid0001", "Seed Artist", "Seed Song");
        var candidates = new[]
        {
            new TrackRadioDiscoveryCandidate(Track("vidSkip0001", "Artist A", "Skipped Track"), TrackRadioCandidateSource.ListenBrainz),
            new TrackRadioDiscoveryCandidate(Track("vidNorm0001", "Artist B", "Normal Track"), TrackRadioCandidateSource.ListenBrainz),
            new TrackRadioDiscoveryCandidate(Track("vidNorm0002", "Artist B", "Second B"), TrackRadioCandidateSource.ListenBrainz),
            new TrackRadioDiscoveryCandidate(Track("vidNorm0003", "Artist B", "Third B"), TrackRadioCandidateSource.ListenBrainz),
            new TrackRadioDiscoveryCandidate(Track("vidLike0001", "Artist C", "Liked Track"), TrackRadioCandidateSource.ListenBrainz)
        };
        var signals = new List<UserTrackSignal>
        {
            new()
            {
                Provider = "youtube",
                ExternalId = "vidSkip0001",
                Artist = "Artist A",
                Title = "Skipped Track",
                PlayCount = 4,
                CompletedCount = 0,
                EarlySkipCount = 4,
                IsLiked = false
            },
            new()
            {
                Provider = "youtube",
                ExternalId = "vidLike0001",
                Artist = "Artist C",
                Title = "Liked Track",
                PlayCount = 5,
                CompletedCount = 5,
                EarlySkipCount = 0,
                IsLiked = true
            }
        };

        var ranked = svc.RankTrackRadioCandidates(seed, candidates, signals);

        Assert.DoesNotContain(ranked, c => c.Track.ExternalId == "vidSkip0001");
        Assert.Equal("vidLike0001", ranked[0].Track.ExternalId);
        Assert.Equal(2, ranked.Count(c => c.Track.Artist == "Artist B"));
    }

    [Fact]
    public async Task ExclusionsAndPartialResultsArePreservedWhenSecondCandidateFails()
    {
        var client = new StubListenBrainzClient
        {
            Candidates =
            [
                new ListenBrainzRadioCandidate(RecordingA, RelatedMbidA, "Artist A", 10, SeedMbid, "listenbrainz-lb-radio"),
                new ListenBrainzRadioCandidate(RecordingB, RelatedMbidB, "Artist B", 10, SeedMbid, "listenbrainz-lb-radio")
            ],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [RecordingA] = new ListenBrainzRecordingMetadataDto
                {
                    Recording = new ListenBrainzRecordingDetailsDto { Name = "First Song", LengthMilliseconds = 200_000 },
                    Artist = new ListenBrainzRecordingArtistDto
                    {
                        Name = "Artist A",
                        Artists = [new ListenBrainzRecordingArtistCreditDto { ArtistMbid = RelatedMbidA, Name = "Artist A" }]
                    }
                },
                [RecordingB] = new ListenBrainzRecordingMetadataDto
                {
                    Recording = new ListenBrainzRecordingDetailsDto { Name = "Second Song", LengthMilliseconds = 200_000 },
                    Artist = new ListenBrainzRecordingArtistDto
                    {
                        Name = "Artist B",
                        Artists = [new ListenBrainzRecordingArtistCreditDto { ArtistMbid = RelatedMbidB, Name = "Artist B" }]
                    }
                }
            }
        };
        var youtube = new StubYouTubeProvider
        {
            Results = [Track("vidFirst001", "Artist A", "First Song", 200)],
            FailAfterCalls = 2
        };

        var discovery = new ListenBrainzTrackRadioDiscovery(
            client,
            youtube,
            new TrackRadioDiscoverySessionStore(TimeProvider.System),
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<ListenBrainzTrackRadioDiscovery>.Instance);

        var partial = await discovery.DiscoverAsync(Guid.NewGuid(), Guid.NewGuid().ToString("D"), SeedMbid, "https://api");
        Assert.Single(partial.Candidates);
        Assert.True(partial.TemporarilyUnavailable);

        var selector = new TrackRadioBatchSelector(NullLogger<TrackRadioBatchSelector>.Instance);
        var batch = selector.Select(
            partial.Candidates.Select(c => new TrackRadioDiscoveryCandidate(c.Track, TrackRadioCandidateSource.ListenBrainz)),
            20,
            new HashSet<string>(["youtube::vidFirst001"], StringComparer.OrdinalIgnoreCase));
        Assert.Empty(batch.Candidates);
    }

    [Fact]
    public async Task CatalogLookup_PlayableMatch_UsesCanonicalTrackKeyIndependentFromSearchNormalizedName()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Beyoncé",
            NormalizedName = "beyoncé",
            SearchNormalizedName = "beyonce"
        };
        var trackItem = new CatalogTrackItem
        {
            ArtistId = artist.Id,
            Artist = artist,
            Title = "Halo",
            CanonicalKey = YouTubeProvider.BuildCanonicalTrackKey("Beyoncé", "Halo"),
            DurationSeconds = 261
        };
        var source = new CatalogTrackSource
        {
            TrackId = trackItem.Id,
            Track = trackItem,
            Provider = "youtube",
            ProviderTrackId = "vidHalo0001",
            ChannelId = "channel-halo",
            ChannelTitle = "Beyoncé",
            TrustLevel = OfficialTrustLevel.ConfirmedOfficial
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(trackItem);
        db.CatalogTrackSources.Add(source);
        await db.SaveChangesAsync();

        var lookup = new EfTrackRadioCatalogLookup(db);
        var resolved = await lookup.FindPlayableMatchAsync("Beyonce", "Halo", null, "https://api");

        Assert.NotNull(resolved);
        Assert.Equal("vidHalo0001", resolved.ExternalId);
        Assert.Equal("https://api/api/catalog/stream/vidHalo0001", resolved.StreamUrl);
        Assert.Equal("beyoncé", artist.NormalizedName);
    }

    private sealed class StubListenBrainzClient : IListenBrainzClient
    {
        public IReadOnlyList<ListenBrainzRadioCandidate> Candidates { get; init; } = [];
        public IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto> Metadata { get; init; } =
            new Dictionary<string, ListenBrainzRecordingMetadataDto>();

        public Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(
            string seedArtistMbid,
            ListenBrainzRadioQuery? query = null,
            CancellationToken cancellationToken = default) => Task.FromResult(Candidates);

        public Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(
            IReadOnlyCollection<string> recordingMbids,
            CancellationToken cancellationToken = default) => Task.FromResult(Metadata);
    }

    private sealed class StubRadioSource : IListenBrainzTrackRadioSource
    {
        public Exception? Failure { get; init; }
        public Task<ListenBrainzTrackRadioSourceResult> DiscoverAsync(
            Guid userId,
            string sessionId,
            string? seedArtistMbid,
            string baseUrl,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            return Task.FromResult(new ListenBrainzTrackRadioSourceResult([]));
        }
    }

    private sealed class StubYouTubeProvider : IYouTubeProvider
    {
        public bool AlwaysThrowRateLimit { get; set; }
        public TimeSpan? RetryAfter { get; set; }
        public int? FailAfterCalls { get; set; }
        public int SearchCalls { get; private set; }
        public IReadOnlyList<YouTubeCatalogTrack> Results { get; init; } = [];

        public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(
            string query, string baseUrl, int limit = 25, bool officialOnly = true, CancellationToken ct = default)
        {
            SearchCalls++;
            if (AlwaysThrowRateLimit || (FailAfterCalls.HasValue && SearchCalls >= FailAfterCalls.Value))
                throw new YouTubeTemporarilyUnavailableException("rate limited", retryAfter: RetryAfter);
            return Task.FromResult(Results);
        }

        public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);

        public Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(string artistName, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecommendedAlbumResponse>>([]);
    }
}
