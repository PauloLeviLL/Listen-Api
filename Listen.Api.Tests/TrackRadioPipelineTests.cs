using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class TrackRadioPipelineTests
{
    private const string SeedMbid = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public async Task ValidMbid_UsesListenBrainzAndPreservesProvenance()
    {
        var source = new FakeSource(Resolved("candidate001", "Related Artist"));
        var pipeline = Create(source, enabled: true);
        var result = await pipeline.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());

        Assert.Equal(1, source.Calls);
        Assert.Single(result.Candidates);
        Assert.Equal(TrackRadioCandidateSource.ListenBrainz, result.Candidates[0].Source);
        Assert.Equal("listenbrainz-lb-radio", result.Reason);
    }

    [Fact]
    public async Task MissingMbid_ReturnsEmptyAndNeverCallsTextualDiscovery()
    {
        var source = new FakeSource(Resolved("candidate001", "Related Artist"));
        var result = await Create(source, enabled: true).DiscoverAsync(
            Seed(), "Seed Artist", null, "https://api", 20, new HashSet<string>());

        Assert.Equal(0, source.Calls);
        Assert.Empty(result.Candidates);
        Assert.Equal("seed-artist-mbid-unavailable", result.Reason);
    }

    [Fact]
    public async Task FailureAndEmptyListenBrainz_ReturnEmptyWithoutLegacyCandidates()
    {
        var failed = Create(new FakeSource { Failure = new HttpRequestException("offline") }, enabled: true);
        var failedResult = await failed.DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());
        Assert.Empty(failedResult.Candidates);
        Assert.Equal("listenbrainz-temporarily-unavailable", failedResult.Reason);
        Assert.True(failedResult.TemporarilyUnavailable);

        var emptySource = new FakeSource();
        var empty = await Create(emptySource, enabled: true).DiscoverAsync(
            Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());
        Assert.Equal(1, emptySource.Calls);
        Assert.Empty(empty.Candidates);
        Assert.Equal("no-valid-listenbrainz-candidates", empty.Reason);
        Assert.False(empty.TemporarilyUnavailable);
    }

    [Fact]
    public async Task OutsideNeighborhoodReasonIsPreservedAndNotReportedAsExhaustion()
    {
        var source = new FakeSource { Result = new ListenBrainzTrackRadioSourceResult(
            Array.Empty<ListenBrainzResolvedTrackCandidate>(), Reason: "seed-outside-root-neighborhood") };
        var result = await Create(source, true).DiscoverAsync(
            Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());

        Assert.Empty(result.Candidates);
        Assert.Equal("seed-outside-root-neighborhood", result.Reason);
        Assert.False(result.TemporarilyUnavailable);
        Assert.False(result.HasMoreToProcess);
    }

    [Fact]
    public async Task PartialCandidatesRemainAvailableWhenSourceIsTemporarilyUnavailable()
    {
        var source = new FakeSource(Resolved("candidate001", "Related Artist"))
        {
            Result = new ListenBrainzTrackRadioSourceResult(
                [Resolved("candidate001", "Related Artist")], true, Reason: "musicbrainz-temporarily-unavailable")
        };
        var result = await Create(source, true).DiscoverAsync(
            Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());

        Assert.Single(result.Candidates);
        Assert.True(result.TemporarilyUnavailable);
        Assert.Equal("musicbrainz-temporarily-unavailable", result.Reason);
    }

    [Fact]
    public async Task SeedDuplicateSeedArtistAndExcludedTracksAreRemoved()
    {
        var seed = Seed();
        var sameArtist = new ListenBrainzResolvedTrackCandidate(Track("candidate001", "Other", "Seed Artist"),
            Guid.NewGuid().ToString(), SeedMbid, "Seed Artist", SeedMbid, 1, "listenbrainz-lb-radio");
        var sameTrack = new ListenBrainzResolvedTrackCandidate(seed with { ExternalId = "otherSeed01" },
            Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "Related", SeedMbid, 1, "listenbrainz-lb-radio");
        var excluded = Resolved("candidate002", "Another Artist");
        var result = await Create(new FakeSource(sameArtist, sameTrack, excluded), true).DiscoverAsync(
            seed, "Seed Artist", SeedMbid, "https://api", 20,
            new HashSet<string>([$"youtube::{Id("candidate002")}"], StringComparer.OrdinalIgnoreCase));

        Assert.Empty(result.Candidates);
        Assert.Equal(3, result.Counts.ListenBrainzResolved);
        Assert.Equal(0, result.Counts.ListenBrainzAfterExclusions);
    }

    [Fact]
    public async Task DiversityCapLimitsTwoPerArtistAndReturnsPartialWithoutFallback()
    {
        var source = new FakeSource(Enumerable.Range(1, 20).Select(i => Resolved($"track{i:D7}", "Same Artist")).ToArray());
        var result = await Create(source, true).DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());

        Assert.Equal(2, result.Candidates.Count);
        Assert.Equal(2, result.Counts.ListenBrainzAfterDiversity);
    }

    [Fact]
    public async Task DiscoveryRetainsPoolBeyondRequestedBatchSoSelectorCanSignalRefill()
    {
        var sourceCandidates = Enumerable.Range(1, 15)
            .SelectMany(artist => Enumerable.Range(1, 2)
                .Select(track => Resolved($"a{artist:D2}t{track:D2}", $"Related Artist {artist:D2}")))
            .ToArray();
        var result = await Create(new FakeSource(sourceCandidates), true).DiscoverAsync(
            Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());
        var batch = new TrackRadioBatchSelector(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrackRadioBatchSelector>.Instance)
            .Select(result.Candidates, 20, new HashSet<string>());

        Assert.Equal(30, result.Candidates.Count);
        Assert.Equal(20, batch.Candidates.Count);
        Assert.True(batch.HasMore);

        var excluded = batch.Candidates
            .Select(candidate => $"{candidate.Track.Provider}::{candidate.Track.ExternalId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var refill = await Create(new FakeSource(sourceCandidates), true).DiscoverAsync(
            Seed(), "Seed Artist", SeedMbid, "https://api", 20, excluded);
        var refillBatch = new TrackRadioBatchSelector(Microsoft.Extensions.Logging.Abstractions.NullLogger<TrackRadioBatchSelector>.Instance)
            .Select(refill.Candidates, 20, excluded);

        Assert.Equal(10, refillBatch.Candidates.Count);
        Assert.False(refillBatch.HasMore);
        Assert.DoesNotContain(refillBatch.Candidates, candidate => excluded.Contains($"{candidate.Track.Provider}::{candidate.Track.ExternalId}"));
    }

    [Fact]
    public async Task DisabledFeature_ReturnsEmptyWithReason()
    {
        var source = new FakeSource(Resolved("candidate001", "Related Artist"));
        var result = await Create(source, enabled: false).DiscoverAsync(Seed(), "Seed Artist", SeedMbid, "https://api", 20, new HashSet<string>());
        Assert.Equal(0, source.Calls);
        Assert.Empty(result.Candidates);
        Assert.Equal("feature-disabled", result.Reason);
    }

    [Fact]
    public void YoutubeIdShapeIsNotTreatedAsPlaybackAvailability()
    {
        Assert.True(TrackRadioProviderReference.HasValidShape(Track("abcdefghijk", "Song", "Artist")));
        Assert.False(TrackRadioProviderReference.HasValidShape(Track("abcdefghij!", "Song", "Artist")));
    }

    private static TrackRadioDiscoveryPipeline Create(FakeSource source, bool enabled) => new(
        source, Options.Create(new ListenBrainzOptions { TrackRadioEnabled = enabled }),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<TrackRadioDiscoveryPipeline>.Instance);

    private static YouTubeCatalogTrack Seed() => Track("seed1234567", "Seed Song", "Seed Artist");
    private static YouTubeCatalogTrack Track(string id, string title, string artist) =>
        new("youtube", Id(id), title, artist, "", 210, "", "https://listen.example/stream/" + id);
    private static string Id(string id) => id.Length == 11 ? id : id.PadRight(11, '0')[..11];
    private static ListenBrainzResolvedTrackCandidate Resolved(string id, string artist) => new(
        Track(id, $"Song {id}", artist), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), artist,
        SeedMbid, 300, "listenbrainz-lb-radio");

    private sealed class FakeSource(params ListenBrainzResolvedTrackCandidate[] candidates) : IListenBrainzTrackRadioSource
    {
        public int Calls { get; private set; }
        public Exception? Failure { get; init; }
        public ListenBrainzTrackRadioSourceResult? Result { get; init; }
        public Task<ListenBrainzTrackRadioSourceResult> DiscoverAsync(Guid userId, string sessionId, string? seedArtistMbid, string baseUrl, CancellationToken cancellationToken = default)
        {
            Calls++;
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            return Task.FromResult(Result ?? new ListenBrainzTrackRadioSourceResult(candidates));
        }
    }
}
