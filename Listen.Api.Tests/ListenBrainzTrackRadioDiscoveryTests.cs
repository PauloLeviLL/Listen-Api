using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class ListenBrainzTrackRadioDiscoveryTests
{
    private const string Seed = "11111111-1111-1111-1111-111111111111";
    private const string Related = "22222222-2222-2222-2222-222222222222";
    private const string Recording = "33333333-3333-3333-3333-333333333333";

    [Fact]
    public async Task ResolvesOnlyExactOfficialStudioCandidate_ExcludesSeedAndDuplicates()
    {
        var client = new FakeClient
        {
            Candidates =
            [
                Candidate(Recording, Related), Candidate(Recording, Related),
                Candidate("44444444-4444-4444-4444-444444444444", Seed)
            ],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [Recording] = MetadataFor("Signal Fire", "North Star", Related, 210_000)
            }
        };
        var youtube = new FakeYouTube
        {
            Results =
            [
                Track("North Star", "Signal Fire (Live)", 210),
                Track("North Star", "Signal Fire", 180),
                Track("North Star", "Signal Fire", 210)
            ]
        };
        var discovery = Create(client, youtube);

        var result = await discovery.DiscoverAsync(Seed, "http://localhost");

        Assert.Single(result.Candidates);
        Assert.Equal("Signal Fire", result.Candidates[0].Track.Title);
        Assert.Equal(Recording, result.Candidates[0].RecordingMbid);
        Assert.Equal(Related, result.Candidates[0].SimilarArtistMbid);
        Assert.Equal(Seed, result.Candidates[0].SeedArtistMbid);
        Assert.Equal(500, result.Candidates[0].TotalListenCount); // provenance only; never passed to ranking.
        Assert.Equal(new[] { Recording }, client.MetadataRequests.Single());
        Assert.Equal(1, youtube.SearchCalls);
    }

    [Fact]
    public async Task MissingOrInvalidSeedMbidDoesNotCallListenBrainz()
    {
        var client = new FakeClient();
        var result = await Create(client, new FakeYouTube()).DiscoverAsync(null, "http://localhost");
        Assert.Empty(result.Candidates);
        Assert.Equal(0, client.RadioCalls);
    }

    [Fact]
    public async Task EquivalentRecordingsAreResolvedByOnlyOneYoutubeSearch()
    {
        const string recordingTwo = "44444444-4444-4444-4444-444444444444";
        var metadata = MetadataFor("Signal Fire", "North Star", Related, 210_000);
        var client = new FakeClient
        {
            Candidates = [Candidate(Recording, Related), Candidate(recordingTwo, Related)],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [Recording] = metadata,
                [recordingTwo] = metadata
            }
        };
        var youtube = new FakeYouTube { Results = [Track("North Star", "Signal Fire", 210)] };

        var result = await Create(client, youtube).DiscoverAsync(Seed, "http://localhost");

        Assert.Single(result.Candidates);
        Assert.Equal(1, youtube.SearchCalls);
    }

    [Fact]
    public async Task EmptyAndProviderFailureReturnEmptyForExistingDiscoveryFallback()
    {
        var emptyClient = new FakeClient();
        Assert.Empty((await Create(emptyClient, new FakeYouTube()).DiscoverAsync(Seed, "http://localhost")).Candidates);

        var failingClient = new FakeClient { Failure = new InvalidOperationException("offline") };
        Assert.Empty((await Create(failingClient, new FakeYouTube()).DiscoverAsync(Seed, "http://localhost")).Candidates);
    }

    [Fact]
    public async Task CancellationIsPropagated()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Create(new FakeClient(), new FakeYouTube()).DiscoverAsync(Seed, "http://localhost", cancellation.Token));
    }

    [Fact]
    public async Task MatchesVevoChannelAndLabelChannelArtistDashTitle()
    {
        const string recordingTwo = "44444444-4444-4444-4444-444444444444";
        const string relatedTwo = "55555555-5555-5555-5555-555555555555";
        var client = new FakeClient
        {
            Candidates = [Candidate(Recording, Related), Candidate(recordingTwo, relatedTwo)],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [Recording] = MetadataFor("Signal Fire", "North Star", Related, 210_000),
                [recordingTwo] = MetadataFor("Echoes", "Silver Wave", relatedTwo, 200_000)
            }
        };
        var youtube = new FakeYouTube
        {
            Results =
            [
                Track("North StarVEVO", "Signal Fire", 210),
                Track("Label Records", "Silver Wave - Echoes", 200)
            ]
        };

        var result = await Create(client, youtube).DiscoverAsync(Seed, "http://localhost");

        Assert.Equal(2, result.Candidates.Count);
        Assert.Equal("North Star", result.Candidates[0].Track.Artist);
        Assert.Equal("Silver Wave", result.Candidates[1].Track.Artist);
        Assert.Equal("Echoes", result.Candidates[1].Track.Title);
    }

    [Fact]
    public async Task YoutubeRateLimitStopsRemainingCandidateSearchesAndKeepsValidMatches()
    {
        const string recordingTwo = "44444444-4444-4444-4444-444444444444";
        var client = new FakeClient
        {
            Candidates = [Candidate(Recording, Related), Candidate(recordingTwo, "55555555-5555-5555-5555-555555555555")],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [Recording] = MetadataFor("Signal Fire", "North Star", Related, 210_000),
                [recordingTwo] = MetadataFor("Second Song", "Other Artist", "55555555-5555-5555-5555-555555555555", 200_000)
            }
        };
        var youtube = new FakeYouTube { Results = [Track("North Star", "Signal Fire", 210)], FailAfterCalls = 2 };

        var result = await Create(client, youtube).DiscoverAsync(Seed, "http://localhost");

        Assert.Single(result.Candidates);
        Assert.True(result.TemporarilyUnavailable);
        Assert.Equal(2, youtube.SearchCalls);
    }

    [Fact]
    public async Task SessionProcessesPoolInInternalBatchesWithoutRepeatingCompletedRecordings()
    {
        var artistOne = "55555555-5555-5555-5555-555555555555";
        var artistTwo = "66666666-6666-6666-6666-666666666666";
        var recordingTwo = "44444444-4444-4444-4444-444444444444";
        var recordingThree = "77777777-7777-7777-7777-777777777777";
        var client = new FakeClient
        {
            Candidates = [Candidate(Recording, Related), Candidate(recordingTwo, artistOne), Candidate(recordingThree, artistTwo)],
            Metadata = new Dictionary<string, ListenBrainzRecordingMetadataDto>
            {
                [Recording] = MetadataFor("Signal Fire", "North Star", Related, 210_000),
                [recordingTwo] = MetadataFor("Second Song", "Artist One", artistOne, 200_000),
                [recordingThree] = MetadataFor("Third Song", "Artist Two", artistTwo, 190_000)
            }
        };
        var youtube = new FakeYouTube
        {
            SearchHandler = query => query switch
            {
                "North Star Signal Fire" => [Track("North Star", "Signal Fire", 210)],
                "Artist One Second Song" => [Track("Artist One", "Second Song", 200) with { ExternalId = "second00001" }],
                "Artist Two Third Song" => [Track("Artist Two", "Third Song", 190) with { ExternalId = "third000001" }],
                _ => []
            }
        };
        var discovery = new ListenBrainzTrackRadioDiscovery(client, youtube,
            new TrackRadioDiscoverySessionStore(TimeProvider.System),
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true, MaxTrackRadioCandidatesToResolve = 1 }),
            NullLogger<ListenBrainzTrackRadioDiscovery>.Instance);
        var sessionId = Guid.NewGuid().ToString("D");
        var userId = Guid.NewGuid();

        var first = await discovery.DiscoverAsync(userId, sessionId, Seed, "http://localhost");
        var second = await discovery.DiscoverAsync(userId, sessionId, Seed, "http://localhost");
        var third = await discovery.DiscoverAsync(userId, sessionId, Seed, "http://localhost");

        Assert.Single(first.Candidates);
        Assert.True(first.HasMoreToProcess);
        Assert.Equal(2, second.Candidates.Count);
        Assert.True(second.HasMoreToProcess);
        Assert.Equal(3, third.Candidates.Count);
        Assert.False(third.HasMoreToProcess);
        Assert.Equal(1, client.RadioCalls);
        Assert.Equal(3, youtube.SearchCalls);
    }

    [Fact]
    public async Task SeedOutsideRootNeighborhoodIsNotStartedAndKeepsItsReason()
    {
        const string outsideArtist = "88888888-8888-8888-8888-888888888888";
        var client = new FakeClient { Candidates = [Candidate(Recording, Related)] };
        var discovery = Create(client, new FakeYouTube());
        var userId = Guid.NewGuid();
        var sessionId = Guid.NewGuid().ToString("D");

        await discovery.DiscoverAsync(userId, sessionId, Seed, "http://localhost");
        var outside = await discovery.DiscoverAsync(userId, sessionId, outsideArtist, "http://localhost");

        Assert.Empty(outside.Candidates);
        Assert.False(outside.TemporarilyUnavailable);
        Assert.Equal("seed-outside-root-neighborhood", outside.Reason);
        Assert.Equal(1, client.RadioCalls);
    }

    private static ListenBrainzTrackRadioDiscovery Create(FakeClient client, FakeYouTube youtube) => new(
        client, youtube, new TrackRadioDiscoverySessionStore(TimeProvider.System),
        Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true, MaxTrackRadioCandidatesToResolve = 20 }),
        NullLogger<ListenBrainzTrackRadioDiscovery>.Instance);

    private static ListenBrainzRadioCandidate Candidate(string recording, string artist) =>
        new(recording, artist, "North Star", 500, Seed, "listenbrainz-lb-radio");

    private static ListenBrainzRecordingMetadataDto MetadataFor(string title, string artist, string mbid, long length) => new()
    {
        Recording = new ListenBrainzRecordingDetailsDto { Name = title, LengthMilliseconds = length },
        Artist = new ListenBrainzRecordingArtistDto
        {
            Name = artist,
            Artists = [new ListenBrainzRecordingArtistCreditDto { Name = artist, ArtistMbid = mbid }]
        }
    };

    private static YouTubeCatalogTrack Track(string artist, string title, int duration) =>
        new("youtube", "abcdefghijk", title, artist, string.Empty, duration, string.Empty, string.Empty);

    private sealed class FakeClient : IListenBrainzClient
    {
        public IReadOnlyList<ListenBrainzRadioCandidate> Candidates { get; init; } = Array.Empty<ListenBrainzRadioCandidate>();
        public IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto> Metadata { get; init; } = new Dictionary<string, ListenBrainzRecordingMetadataDto>();
        public Exception? Failure { get; init; }
        public int RadioCalls { get; private set; }
        public List<string[]> MetadataRequests { get; } = [];

        public Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(string mbid, ListenBrainzRadioQuery? query = null, CancellationToken cancellationToken = default)
        {
            RadioCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            return Task.FromResult(Candidates);
        }

        public Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MetadataRequests.Add(ids.ToArray());
            return Task.FromResult(Metadata);
        }
    }

    private sealed class FakeYouTube : IYouTubeProvider
    {
        public IReadOnlyList<YouTubeCatalogTrack> Results { get; init; } = Array.Empty<YouTubeCatalogTrack>();
        public int SearchCalls { get; private set; }
        public int? FailAfterCalls { get; init; }
        public Func<string, IReadOnlyList<YouTubeCatalogTrack>>? SearchHandler { get; init; }
        public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(Results.FirstOrDefault());
        public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(string query, string baseUrl, int limit = 25, bool officialOnly = true, CancellationToken ct = default)
        {
            SearchCalls++;
            Assert.True(officialOnly);
            if (FailAfterCalls is not null && SearchCalls >= FailAfterCalls)
                throw new YoutubeExplode.Exceptions.RequestLimitExceededException("rate limited");
            return Task.FromResult(SearchHandler?.Invoke(query) ?? Results);
        }
        public Task<IReadOnlyList<Listen.Api.Contracts.RecommendedAlbumResponse>> GetArtistAlbumsAsync(string artistName, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Listen.Api.Contracts.RecommendedAlbumResponse>>(Array.Empty<Listen.Api.Contracts.RecommendedAlbumResponse>());
    }
}
