using System.Net;
using System.Text;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class ListenBrainzExploreRadioTests
{
    private const string Mbid1 = "11111111-1111-4111-8111-111111111111";
    private const string Mbid2 = "22222222-2222-4222-8222-222222222222";

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];
        public int CallCount => RequestedUris.Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri!);
            return respond(request, cancellationToken);
        }
    }

    private static ListenBrainzClient CreateClient(FakeHandler handler, ListenBrainzOptions? options = null)
    {
        var opts = options ?? new ListenBrainzOptions
        {
            ExploreCacheMinutes = 360,
            MinimumRequestInterval = TimeSpan.FromSeconds(1)
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.listenbrainz.org") };
        return new ListenBrainzClient(
            http,
            Options.Create(opts),
            new MemoryCache(new MemoryCacheOptions()),
            new ListenBrainzRequestGate(TimeSpan.Zero));
    }

    // --- Prompt builder ---

    [Fact]
    public void PromptBuilder_CombinesValidatedArtistAndSortedNormalizedTags()
    {
        var prompt = ListenBrainzExplorePromptBuilder.Build(
            "Dream Theater",
            ["Progressive Metal", "Rock", "progressive metal", "Metal"],
            "easy");

        Assert.Equal("artist:(dream theater):3:easy tag:(metal):2 tag:(progressive metal):2 tag:(rock):2", prompt);
    }

    [Fact]
    public void PromptBuilder_BuildsArtistOnlyWhenTagsAreMissing()
    {
        var prompt = ListenBrainzExplorePromptBuilder.Build("Opeth", tags: null, mode: "medium");
        Assert.Equal("artist:(opeth):3:medium", prompt);
    }

    [Fact]
    public void PromptBuilder_SanitizesInjectionCharactersAndLimitsLength()
    {
        var injected = ListenBrainzExplorePromptBuilder.Build(
            "Artist):1 tag:(evil",
            ["rock):99 artist:(injected"],
            "easy");

        Assert.NotNull(injected);
        Assert.Equal("artist:(artist 1 tag evil):3:easy tag:(rock 99 artist injected):2", injected);
        Assert.True(injected!.Length <= ListenBrainzExplorePromptBuilder.MaxPromptLength);

        Assert.Null(ListenBrainzExplorePromptBuilder.Build("   "));
        Assert.Null(ListenBrainzExplorePromptBuilder.Build("():\"\\"));
    }

    [Fact]
    public void PromptBuilder_SanitizesCommasInArtistAndTagsWithoutSplittingTroiValues()
    {
        var prompt = ListenBrainzExplorePromptBuilder.Build(
            "Earth, Wind & Fire",
            ["funk, soul", "disco"],
            "easy");

        Assert.NotNull(prompt);
        Assert.Equal("artist:(earth wind fire):3:easy tag:(disco):2 tag:(funk soul):2", prompt);
        Assert.DoesNotContain(",", prompt, StringComparison.Ordinal);
        Assert.True(prompt!.Length <= ListenBrainzExplorePromptBuilder.MaxPromptLength);
    }

    // --- Client HTTP & cache ---

    [Fact]
    public async Task GetExploreRadioAsync_ParsesJspfUrlsBareUuidsArraysAndDeduplicates()
    {
        var json = $$"""
            {
              "payload": {
                "jspf": {
                  "playlist": {
                    "track": [
                      { "identifier": "https://musicbrainz.org/recording/{{Mbid1}}", "title": "Song 1", "creator": "Artist 1" },
                      { "identifier": ["https://musicbrainz.org/recording/{{Mbid1}}"], "title": "Song 1 dup", "creator": "Artist 1" },
                      { "identifier": ["{{Mbid2}}"], "title": "Song 2", "creator": "Artist 2" },
                      { "identifier": "invalid-id", "title": "Bad", "creator": "Bad" }
                    ]
                  }
                },
                "feedback": []
              }
            }
            """;
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));
        using var client = CreateClient(handler);

        var prompt = ListenBrainzExplorePromptBuilder.Build("Dream Theater", ["progressive metal"])!;
        var query = new ListenBrainzExploreRadioQuery(prompt, "easy");

        var first = await client.GetExploreRadioAsync(query);
        var second = await client.GetExploreRadioAsync(query);

        Assert.Equal(2, first.Count);
        Assert.Equal(Mbid1, first[0].RecordingMbid);
        Assert.Equal("Song 1", first[0].Title);
        Assert.Equal("Artist 1", first[0].Artist);
        Assert.Equal(Mbid2, first[1].RecordingMbid);
        Assert.Equal(2, second.Count);
        Assert.Equal(1, handler.CallCount);
        Assert.Contains("/1/explore/lb-radio", handler.RequestedUris.Single().AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("mode=easy", handler.RequestedUris.Single().Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetExploreRadioAsync_HandlesEmptyPlaylistAndInvalidJson()
    {
        var emptyHandler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"payload":{"jspf":{"playlist":{"track":[]}},"feedback":[]}}""", Encoding.UTF8, "application/json")
        }));
        using var emptyClient = CreateClient(emptyHandler);
        var emptyResult = await emptyClient.GetExploreRadioAsync(new ListenBrainzExploreRadioQuery("artist:(opeth):3:easy"));
        Assert.Empty(emptyResult);

        var badHandler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{not-json", Encoding.UTF8, "application/json")
        }));
        using var badClient = CreateClient(badHandler);
        await Assert.ThrowsAsync<ListenBrainzApiException>(() =>
            badClient.GetExploreRadioAsync(new ListenBrainzExploreRadioQuery("artist:(opeth):3:easy")));
    }

    [Fact]
    public async Task GetExploreRadioAsync_Handles429WithResetIn500TimeoutAndCancellation()
    {
        var handler429 = new FakeHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.Add("X-RateLimit-Reset-In", "23");
            return Task.FromResult(response);
        });
        using var client429 = CreateClient(handler429);
        var ex429 = await Assert.ThrowsAsync<ListenBrainzApiException>(() =>
            client429.GetExploreRadioAsync(new ListenBrainzExploreRadioQuery("artist:(opeth):3:easy")));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex429.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(23), ex429.RetryAfter);

        var handler500 = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var client500 = CreateClient(handler500);
        var ex500 = await Assert.ThrowsAsync<ListenBrainzApiException>(() =>
            client500.GetExploreRadioAsync(new ListenBrainzExploreRadioQuery("artist:(opeth):3:easy")));
        Assert.Equal(HttpStatusCode.InternalServerError, ex500.StatusCode);

        var timeoutHandler = new FakeHandler((_, _) => throw new TaskCanceledException("timeout"));
        using var timeoutClient = CreateClient(timeoutHandler);
        await Assert.ThrowsAsync<ListenBrainzTimeoutException>(() =>
            timeoutClient.GetExploreRadioAsync(new ListenBrainzExploreRadioQuery("artist:(opeth):3:easy")));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelHandler = new FakeHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var cancelClient = CreateClient(cancelHandler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelClient.GetExploreRadioAsync(new ListenBrainzExploreRadioQuery("artist:(opeth):3:easy"), cts.Token));
    }

    [Fact]
    public void OptionsRejectNegativeExploreCacheMinutes()
    {
        var invalid = new ListenBrainzOptions { ExploreCacheMinutes = -1 };
        Assert.Throws<InvalidOperationException>(() => invalid.Validate());
    }

    // --- Pipeline integration tests ---

    private sealed class FakeArtistRadioSource(ListenBrainzTrackRadioSourceResult result)
        : IListenBrainzTrackRadioSource
    {
        public int Calls { get; private set; }

        public Task<ListenBrainzTrackRadioSourceResult> DiscoverAsync(
            Guid userId,
            string sessionId,
            string? seedArtistMbid,
            string baseUrl,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeExploreClient(Func<ListenBrainzExploreRadioQuery, CancellationToken, Task<IReadOnlyList<ListenBrainzExploreRadioTrack>>> respond)
        : IListenBrainzClient
    {
        public List<ListenBrainzExploreRadioQuery> Queries { get; } = [];

        public Task<IReadOnlyList<ListenBrainzRadioCandidate>> GetArtistRadioAsync(
            string seedArtistMbid,
            ListenBrainzRadioQuery? query = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ListenBrainzRadioCandidate>>([]);

        public Task<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>> GetRecordingMetadataAsync(
            IReadOnlyCollection<string> recordingMbids,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, ListenBrainzRecordingMetadataDto>>(
                new Dictionary<string, ListenBrainzRecordingMetadataDto>());

        public Task<IReadOnlyList<ListenBrainzExploreRadioTrack>> GetExploreRadioAsync(
            ListenBrainzExploreRadioQuery query,
            CancellationToken cancellationToken = default)
        {
            Queries.Add(query);
            return respond(query, cancellationToken);
        }
    }

    private sealed class FakeCatalogLookup(
        Func<string, string, YouTubeCatalogTrack?> resolve,
        IReadOnlyList<TrackRadioDiscoveryCandidate>? fallbackCandidates = null)
        : ITrackRadioCatalogLookup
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
            Task.FromResult(fallbackCandidates ?? []);

        public Task<YouTubeCatalogTrack?> FindSeedMetadataAsync(
            string provider,
            string externalId,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(null);
    }

    private static YouTubeCatalogTrack MakeTrack(string id, string artist, string title) =>
        new("youtube", id, title, artist, "Album", 240, "https://example.com/art.jpg", $"https://example.com/api/catalog/stream/youtube/{id}");

    [Fact]
    public async Task Pipeline_UsesExploreAndExcludesSeedEquivalentVersionsAndDuplicates()
    {
        var seed = MakeTrack("aaaaaaaaaaa", "Dream Theater", "Pull Me Under");
        var validTrack = MakeTrack("bbbbbbbbbbb", "Symphony X", "Sea of Lies");
        var explore = new FakeExploreClient((_, _) => Task.FromResult<IReadOnlyList<ListenBrainzExploreRadioTrack>>(
        [
            new ListenBrainzExploreRadioTrack(Mbid1, "Pull Me Under (Live)", "Dream Theater", "p"),
            new ListenBrainzExploreRadioTrack(Mbid2, "Sea of Lies", "Symphony X", "p"),
            new ListenBrainzExploreRadioTrack(Mbid2, "Sea of Lies (Duplicate MBID)", "Symphony X", "p"),
            new ListenBrainzExploreRadioTrack("33333333-3333-4333-8333-333333333333", "Sea of Lies (Remastered)", "Symphony X", "p")
        ]));
        var artistRadio = new FakeArtistRadioSource(new ListenBrainzTrackRadioSourceResult([]));
        var lookup = new FakeCatalogLookup((artist, title) =>
            artist == "Symphony X" ? validTrack with { Title = title } : MakeTrack("ccccccccccc", artist, title));
        var pipeline = new TrackRadioDiscoveryPipeline(
            artistRadio,
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            lookup,
            explore);

        var result = await pipeline.DiscoverAsync(
            Guid.NewGuid(),
            "sess-1",
            seed,
            "Dream Theater",
            "44444444-4444-4444-8444-444444444444",
            "https://example.com",
            desiredCount: 10,
            excludedIdentifiers: new HashSet<string>(),
            seedTags: ["Progressive Metal", "Metal"]);

        Assert.Equal("explore-lb-radio", result.Reason);
        Assert.False(result.TemporarilyUnavailable);
        Assert.Single(result.Candidates);
        Assert.Equal("Symphony X", result.Candidates[0].Track.Artist);
        Assert.Equal("explore-lb-radio", result.Candidates[0].DiscoverySource);
        Assert.Equal(0, artistRadio.Calls);
        Assert.Single(explore.Queries);
        Assert.Equal("artist:(dream theater):3:easy tag:(metal):2 tag:(progressive metal):2", explore.Queries[0].Prompt);
    }

    [Fact]
    public async Task Pipeline_FallsBackToArtistRadioWhenExploreIsEmptyOrPromptSkipped()
    {
        var seed = MakeTrack("aaaaaaaaaaa", "Opeth", "Windowpane");
        var artistCandidate = new ListenBrainzResolvedTrackCandidate(
            MakeTrack("ddddddddddd", "Porcupine Tree", "Trains"),
            Mbid1,
            "55555555-5555-4555-8555-555555555555",
            "Porcupine Tree",
            "44444444-4444-4444-8444-444444444444",
            100,
            "listenbrainz-lb-radio");
        var emptyExplore = new FakeExploreClient((_, _) => Task.FromResult<IReadOnlyList<ListenBrainzExploreRadioTrack>>([]));
        var artistRadio = new FakeArtistRadioSource(new ListenBrainzTrackRadioSourceResult([artistCandidate]));
        var pipeline = new TrackRadioDiscoveryPipeline(
            artistRadio,
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            new FakeCatalogLookup((_, _) => null),
            emptyExplore);

        var resultEmpty = await pipeline.DiscoverAsync(
            Guid.NewGuid(),
            "sess-2",
            seed,
            "Opeth",
            "44444444-4444-4444-8444-444444444444",
            "https://example.com",
            desiredCount: 10,
            excludedIdentifiers: new HashSet<string>(),
            seedTags: null);

        Assert.Equal("listenbrainz-lb-radio", resultEmpty.Reason);
        Assert.Single(resultEmpty.Candidates);
        Assert.Equal(1, artistRadio.Calls);

        var skippedArtistRadio = new FakeArtistRadioSource(new ListenBrainzTrackRadioSourceResult([artistCandidate]));
        var skippedExplore = new FakeExploreClient((_, _) => throw new InvalidOperationException("should not be called"));
        var skippedPipeline = new TrackRadioDiscoveryPipeline(
            skippedArtistRadio,
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            new FakeCatalogLookup((_, _) => null),
            skippedExplore);

        var resultSkipped = await skippedPipeline.DiscoverAsync(
            Guid.NewGuid(),
            "sess-3",
            seed,
            "   ",
            "44444444-4444-4444-8444-444444444444",
            "https://example.com",
            desiredCount: 10,
            excludedIdentifiers: new HashSet<string>(),
            seedTags: null);

        Assert.Equal("listenbrainz-lb-radio", resultSkipped.Reason);
        Assert.Single(resultSkipped.Candidates);
        Assert.Empty(skippedExplore.Queries);
    }

    [Fact]
    public async Task Pipeline_PreservesTemporarilyUnavailableDiagnosticWhenExploreFailsAndArtistRadioEmpty()
    {
        var seed = MakeTrack("aaaaaaaaaaa", "Opeth", "Windowpane");
        var failingExplore = new FakeExploreClient((_, _) =>
            throw new ListenBrainzApiException("rate limited", HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(15)));
        var artistRadio = new FakeArtistRadioSource(new ListenBrainzTrackRadioSourceResult([]));
        var pipeline = new TrackRadioDiscoveryPipeline(
            artistRadio,
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            new FakeCatalogLookup((_, _) => null),
            failingExplore);

        var result = await pipeline.DiscoverAsync(
            Guid.NewGuid(),
            "sess-4",
            seed,
            "Opeth",
            "44444444-4444-4444-8444-444444444444",
            "https://example.com",
            desiredCount: 10,
            excludedIdentifiers: new HashSet<string>(),
            seedTags: ["progressive metal"]);

        Assert.True(result.TemporarilyUnavailable);
        Assert.Equal("explore-temporarily-unavailable", result.Reason);
        Assert.Equal(TimeSpan.FromSeconds(15), result.RetryAfter);
        Assert.Empty(result.Candidates);
        Assert.Equal(1, artistRadio.Calls);
    }

    [Fact]
    public async Task Pipeline_PreservesCatalogArtistFallbackWhenExploreAndArtistRadioReturnEmpty()
    {
        var seed = MakeTrack("aaaaaaaaaaa", "Dream Theater", "Pull Me Under");
        var catalogFallback = new[]
        {
            new TrackRadioDiscoveryCandidate(MakeTrack("eeeeeeeeeee", "Dream Theater", "Metropolis"), TrackRadioCandidateSource.CatalogFallback, DiscoverySource: "catalog-artist"),
            new TrackRadioDiscoveryCandidate(MakeTrack("fffffffffff", "Dream Theater", "Take the Time"), TrackRadioCandidateSource.CatalogFallback, DiscoverySource: "catalog-artist")
        };
        var explore = new FakeExploreClient((_, _) => Task.FromResult<IReadOnlyList<ListenBrainzExploreRadioTrack>>([]));
        var artistRadio = new FakeArtistRadioSource(new ListenBrainzTrackRadioSourceResult([]));
        var pipeline = new TrackRadioDiscoveryPipeline(
            artistRadio,
            Options.Create(new ListenBrainzOptions { TrackRadioEnabled = true }),
            NullLogger<TrackRadioDiscoveryPipeline>.Instance,
            new FakeCatalogLookup((_, _) => null, catalogFallback),
            explore);

        var result = await pipeline.DiscoverAsync(
            Guid.NewGuid(),
            "sess-5",
            seed,
            "Dream Theater",
            "44444444-4444-4444-8444-444444444444",
            "https://example.com",
            desiredCount: 10,
            excludedIdentifiers: new HashSet<string>(),
            seedTags: null);

        Assert.Equal("catalog-artist", result.Reason);
        Assert.Equal(2, result.Candidates.Count);
        Assert.All(result.Candidates, c => Assert.Equal("catalog-artist", c.DiscoverySource));
    }
}
