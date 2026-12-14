using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class TrackRadioPipelineTests
{
    private const string SeedMbid = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public async Task ListenBrainzSufficient_SkipsLegacyDiscovery()
    {
        var source = new FakeSource(Resolved("one", "Artist One"), Resolved("two", "Artist Two"));
        var pipeline = Create(source, enabled: true, minimum: 2);
        var legacyCalls = 0;

        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 2,
            new HashSet<string>(), (_, _) =>
            {
                legacyCalls++;
                return Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([]);
            });

        Assert.Equal(2, result.Candidates.Count);
        Assert.Equal(TrackRadioCandidateSource.ListenBrainz, result.Candidates[0].Source);
        Assert.Equal(0, legacyCalls);
        Assert.Equal(1, source.Calls);
        Assert.False(result.LegacyFallbackUsed);
    }

    [Fact]
    public async Task ListenBrainzInsufficient_LegacyComplementsOnlyMissingCandidates()
    {
        var source = new FakeSource(Resolved("lb1", "Related Artist"));
        var pipeline = Create(source, enabled: true, minimum: 2);
        var legacyLimit = 0;
        var legacyTrack = Track("legacy", "Legacy Song", "Another Artist");

        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 3,
            new HashSet<string>(), (limit, _) =>
            {
                legacyLimit = limit;
                return Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([legacyTrack]);
            });

        Assert.Equal(1, source.Calls);
        Assert.Equal(6, legacyLimit);
        Assert.Equal(2, result.Candidates.Count);
        Assert.Equal(2, result.Counts.CombinedAfterDeduplication);
        Assert.Equal(TrackRadioCandidateSource.ListenBrainz, result.Candidates[0].Source);
        Assert.Equal(TrackRadioCandidateSource.LegacyDiscovery, result.Candidates[1].Source);
    }

    [Fact]
    public async Task ListenBrainzFailureOrEmpty_UsesLegacyFallback()
    {
        var source = new FakeSource { Failure = new HttpRequestException("offline") };
        var pipeline = Create(source, enabled: true, minimum: 1);
        var legacy = Track("legacy", "Legacy Song", "Other Artist");
        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 1,
            new HashSet<string>(), (_, _) => Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([legacy]));
        Assert.Single(result.Candidates);
        Assert.Equal(TrackRadioCandidateSource.LegacyDiscovery, result.Candidates[0].Source);

        var emptySource = new FakeSource();
        var emptyResult = await Create(emptySource, enabled: true, minimum: 1).DiscoverAsync(
            Seed(), "Seed Artist", SeedMbid, "https://api", 1, new HashSet<string>(),
            (_, _) => Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([legacy]));
        Assert.Equal(1, emptySource.Calls);
        Assert.Single(emptyResult.Candidates);
    }

    [Fact]
    public async Task MissingMbidOrDisabledFlag_PreservesLegacyFlowWithoutCallingListenBrainz()
    {
        var noMbidSource = new FakeSource(Resolved("lb", "Related"));
        var noMbidResult = await Create(noMbidSource, enabled: true, minimum: 1).DiscoverAsync(
            Seed(), "Seed Artist", null, "https://api", 1, new HashSet<string>(),
            (_, _) => Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([Track("old", "Old", "Other")]));
        Assert.Equal(0, noMbidSource.Calls);
        Assert.Equal(TrackRadioCandidateSource.LegacyDiscovery, Assert.Single(noMbidResult.Candidates).Source);

        var disabledSource = new FakeSource();
        await Create(disabledSource, enabled: false, minimum: 1).DiscoverAsync(
            Seed(), "Seed Artist", SeedMbid, "https://api", 1, new HashSet<string>(),
            (_, _) => Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([]));
        Assert.Equal(0, disabledSource.Calls);
    }

    [Fact]
    public async Task SeedArtistAndSeedTrackAreExcludedFromBothSources()
    {
        var lbSeedArtist = new ListenBrainzResolvedTrackCandidate(
            Track("lb-seed", "Different Song", "Seed Artist"),
            Guid.NewGuid().ToString(), SeedMbid, "A Misleading Display Name", SeedMbid, 99, "lb-radio");
        var source = new FakeSource(lbSeedArtist, Resolved("lb-good", "Related Artist"));
        var pipeline = Create(source, enabled: true, minimum: 3);
        var oldSeedArtist = Track("old-seed", "Another Song", "Seed Artist");
        var oldSeedTrack = Seed() with { ExternalId = "dupseed0000" };
        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 3,
            new HashSet<string>(), (_, _) => Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([oldSeedArtist, oldSeedTrack]));

        Assert.DoesNotContain(result.Candidates, candidate => candidate.RelatedArtistMbid == SeedMbid);
        Assert.DoesNotContain(result.Candidates, candidate => candidate.Track.Artist == "Seed Artist");
        Assert.DoesNotContain(result.Candidates, candidate => YouTubeProvider.BuildCanonicalTrackKey(candidate.Track.Artist, candidate.Track.Title)
            == YouTubeProvider.BuildCanonicalTrackKey(Seed().Artist, Seed().Title));
    }

    [Fact]
    public async Task ExclusionsAndDeduplicationApplyBeforeSufficiencyDecision()
    {
        var duplicate = Resolved("same", "Related Artist");
        var source = new FakeSource(duplicate, duplicate);
        var pipeline = Create(source, enabled: true, minimum: 2);
        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 2,
            new HashSet<string>([$"youtube::{Id("same")}"], StringComparer.OrdinalIgnoreCase),
            (_, _) => Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([Track("same", "Song", "Related Artist")]));

        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task TwentyRawListenBrainzCandidatesReducedToTwo_RequestFallbackForEffectiveDeficit()
    {
        var sameArtistCandidates = Enumerable.Range(0, 20)
            .Select(index => Resolved(index.ToString("D11"), "One Related Artist"))
            .ToArray();
        var source = new FakeSource(sameArtistCandidates);
        var pipelineLogger = new CapturingLogger<TrackRadioDiscoveryPipeline>();
        var pipeline = Create(source, enabled: true, minimum: 20, pipelineLogger);
        var requestedLegacyLimit = 0;

        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 20,
            new HashSet<string>(), (limit, _) =>
            {
                requestedLegacyLimit = limit;
                return Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([]);
            });

        Assert.Equal(20, result.Counts.ListenBrainzResolved);
        Assert.Equal(20, result.Counts.ListenBrainzAfterDeduplication);
        Assert.Equal(2, result.Counts.ListenBrainzAfterDiversity);
        Assert.Equal(54, requestedLegacyLimit); // (20 requested - 2 effective) * existing 3x overfetch.
        Assert.Contains(pipelineLogger.Messages, message => message.Contains("lbRemovedByArtistDiversity=18", StringComparison.Ordinal));
        Assert.Contains(pipelineLogger.Messages, message => message.Contains("legacyRequestedLimit=54", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CrossSourceDuplicateKeepsListenBrainzProvenance()
    {
        var listenBrainzCandidate = Resolved("lb-duplicate", "Related Artist");
        var pipeline = Create(new FakeSource(listenBrainzCandidate), enabled: true, minimum: 2);
        var duplicateFromLegacy = Track("old-duplicate", listenBrainzCandidate.Track.Title, "Related Artist");
        var additionalLegacy = Track("old-additional", "Additional Song", "Another Artist");

        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 3,
            new HashSet<string>(), (_, _) => Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([duplicateFromLegacy, additionalLegacy]));

        Assert.Equal(2, result.Candidates.Count);
        Assert.Equal(TrackRadioCandidateSource.ListenBrainz, result.Candidates[0].Source);
        Assert.Equal(listenBrainzCandidate.RecordingMbid, result.Candidates[0].RecordingMbid);
    }

    [Fact]
    public void RankingUsesProvenanceTier_NotListenCountOrSeedArtistAlbumOverlap()
    {
        using var db = new Listen.Api.Infrastructure.Persistence.ListenDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Listen.Api.Infrastructure.Persistence.ListenDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var service = new Listen.Api.Services.RecommendationService(db, new FakeYouTubeProvider(),
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Listen.Api.Services.RecommendationService>.Instance);
        var legacy = new TrackRadioDiscoveryCandidate(Track("old", "Same Album Song", "Seed Artist", "Seed Album"), TrackRadioCandidateSource.LegacyDiscovery);
        var lbLowCount = new TrackRadioDiscoveryCandidate(Track("lb", "Other Song", "Related Artist"), TrackRadioCandidateSource.ListenBrainz,
            RecordingMbid: Guid.NewGuid().ToString(), RelatedArtistMbid: Guid.NewGuid().ToString(), TotalListenCount: 1);
        var lbHighCount = lbLowCount with { Track = Track("lb2", "Another Song", "Second Related"), TotalListenCount = 999999 };

        var ranked = service.RankTrackRadioCandidates(Seed(), [legacy, lbLowCount, lbHighCount]);

        Assert.Equal(new[] { Id("lb"), Id("lb2"), Id("old") }, ranked.Select(candidate => candidate.Track.ExternalId));
        Assert.Equal(1, ranked[0].TotalListenCount);
        Assert.Equal(999999, ranked[1].TotalListenCount);
    }

    [Fact]
    public void YoutubeIdShapeIsNotTreatedAsPlaybackAvailability()
    {
        var validShape = Track("abcdefghijk", "Song", "Artist");
        var invalidCharacterButSameLength = Track("abcdefghij!", "Song", "Artist");

        Assert.True(TrackRadioProviderReference.HasValidShape(validShape));
        Assert.False(TrackRadioProviderReference.HasValidShape(invalidCharacterButSameLength));
        // The helper validates syntax only. Embed permission and current availability remain unproven.
    }

    [Fact]
    public void HasMoreOnlyMeansThereAreAdditionalResolvedCandidatesInThisBatch()
    {
        var logger = new CapturingLogger<TrackRadioBatchSelector>();
        var selector = new TrackRadioBatchSelector(logger);
        var candidates = new[]
        {
            new TrackRadioDiscoveryCandidate(Track("first", "First", "Artist One"), TrackRadioCandidateSource.ListenBrainz,
                "recording-mbid-1", "artist-mbid-1", "Artist One", SeedMbid),
            new TrackRadioDiscoveryCandidate(Track("second", "Second", "Artist Two"), TrackRadioCandidateSource.ListenBrainz,
                "recording-mbid-2", "artist-mbid-2", "Artist Two", SeedMbid),
            new TrackRadioDiscoveryCandidate(Track("third", "Third", "Artist Three"), TrackRadioCandidateSource.LegacyDiscovery)
        };

        var exactBatch = selector.Select(candidates.Take(2), 2, new HashSet<string>());
        var overflowBatch = selector.Select(candidates, 2, new HashSet<string>());
        var incompleteBatch = selector.Select(candidates.Take(1), 2, new HashSet<string>());

        Assert.False(exactBatch.HasMore);
        Assert.True(overflowBatch.HasMore);
        Assert.Equal(2, overflowBatch.Candidates.Count);
        Assert.False(incompleteBatch.HasMore);
        Assert.Contains(logger.Messages, message => message.Contains("ListenBrainz", StringComparison.Ordinal)
            && message.Contains("recording-mbid-1", StringComparison.Ordinal)
            && message.Contains("artist-mbid-1", StringComparison.Ordinal));
    }

    private static TrackRadioDiscoveryPipeline Create(
        FakeSource source,
        bool enabled,
        int minimum,
        CapturingLogger<TrackRadioDiscoveryPipeline>? logger = null) => new(
        source,
        Options.Create(new ListenBrainzOptions
        {
            TrackRadioEnabled = enabled,
            MaxTrackRadioCandidatesToResolve = 20,
            MinimumValidTrackRadioCandidates = minimum
        }),
        logger ?? new CapturingLogger<TrackRadioDiscoveryPipeline>());

    private static YouTubeCatalogTrack Seed() => Track("seed1234567", "Seed Song", "Seed Artist", "Seed Album");

    private static YouTubeCatalogTrack Track(string id, string title, string artist, string album = "") =>
        new("youtube", Id(id), title, artist, album, 210, "", "https://listen.example/api/catalog/stream/" + id);

    private static string Id(string id) => id.Length == 11 ? id : id.PadRight(11, '0')[..11];

    private static ListenBrainzResolvedTrackCandidate Resolved(string id, string artist) => new(
        Track(id, $"Song {id}", artist), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), artist,
        SeedMbid, 300, "listenbrainz-lb-radio");

    private sealed class FakeSource(params ListenBrainzResolvedTrackCandidate[] candidates) : IListenBrainzTrackRadioSource
    {
        public int Calls { get; private set; }
        public Exception? Failure { get; init; }
        public Task<IReadOnlyList<ListenBrainzResolvedTrackCandidate>> DiscoverAsync(string? seedArtistMbid, string baseUrl, CancellationToken cancellationToken = default)
        {
            Calls++;
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            return Task.FromResult<IReadOnlyList<ListenBrainzResolvedTrackCandidate>>(candidates);
        }
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
