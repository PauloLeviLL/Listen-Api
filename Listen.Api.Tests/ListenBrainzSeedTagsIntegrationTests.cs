using System.Net;
using System.Security.Claims;
using System.Text;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class ListenBrainzSeedTagsIntegrationTests
{
    private const string ArtistMbid = "a74b1b7f-71a5-4011-9441-d0b5e4122711";
    private const string RecordingMbid = "e7f3fdc0-3d79-4c6e-8db3-1c6802155ebc";
    private const string CandidateMbid = "22222222-2222-4222-8222-222222222222";

    [Fact]
    public async Task ResolveSeedTags_PrioritizesRecordingTagsAndSkipsArtistLookupWhenThreeRecordingTagsExist()
    {
        var artistCalls = 0;
        using var http = new HttpClient(new DelegateHandler((req, _) =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("artist/", StringComparison.Ordinal))
            {
                artistCalls++;
                return Json("""{"tags":[{"name":"ambient","count":10}]}""");
            }
            return Json($$"""
                {"recordings":[{"id":"{{RecordingMbid}}","title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Radiohead"} }],"tags":[{"name":"Alternative Rock","count":10},{"name":"Art Rock","count":7},{"name":"Britpop","count":5},{"name":"Zero Tag","count":0}]}]}
                """);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Karma Police", "Radiohead", "", 261, "", "");

        var resolution = await resolver.ResolveAsync(seed, null);
        var tags = await resolver.ResolveSeedTagsAsync(resolution);

        Assert.Equal(RecordingMbid, resolution.RecordingMbid);
        Assert.Equal(["alternative rock", "art rock", "britpop"], tags);
        Assert.Equal(0, artistCalls);
    }

    [Fact]
    public async Task ResolveSeedTags_ComplementsRecordingTagsWithArtistTagsAndPreservesPriorityInPrompt()
    {
        using var http = new HttpClient(new DelegateHandler((req, _) =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("artist/", StringComparison.Ordinal))
                return Json("""{"tags":[{"name":"aaaa artist tag","count":10},{"name":"experimental","count":8},{"name":"alternative rock","count":5}]}""");

            return Json($$"""
                {"recordings":[{"id":"{{RecordingMbid}}","title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Radiohead"} }],"tags":[{"name":"zzz recording tag","count":4}]}]}
                """);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Karma Police", "Radiohead", "", 261, "", "");

        var resolution = await resolver.ResolveAsync(seed, null);
        var tags = await resolver.ResolveSeedTagsAsync(resolution);
        var prompt = ListenBrainzExplorePromptBuilder.Build(resolution.Seed.Artist, tags, "easy");

        Assert.Equal(["zzz recording tag", "aaaa artist tag", "experimental"], tags);
        Assert.Equal("artist:(radiohead):3:easy tag:(aaaa artist tag):2 tag:(experimental):2 tag:(zzz recording tag):2", prompt);
    }

    [Fact]
    public async Task ResolveSeedTags_FallsBackToArtistTagsWhenRecordingHasNoTags()
    {
        var artistCalls = 0;
        using var http = new HttpClient(new DelegateHandler((req, _) =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("artist/", StringComparison.Ordinal))
            {
                artistCalls++;
                return Json("""{"tags":[{"name":"Post-Rock","count":9},{"name":"Progressive Metal","count":6}]}""");
            }
            return Json($$"""
                {"recordings":[{"id":"{{RecordingMbid}}","title":"Windowpane","length":464000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Opeth"} }]}]}
                """);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Windowpane", "Opeth", "", 464, "", "");

        var resolution = await resolver.ResolveAsync(seed, null);
        var tags = await resolver.ResolveSeedTagsAsync(resolution);

        Assert.Equal(["post-rock", "progressive metal"], tags);
        Assert.Equal(1, artistCalls);
    }

    [Fact]
    public async Task ResolveSeedTags_ReturnsEmptyWhenNeitherRecordingNorArtistHasTags()
    {
        using var http = new HttpClient(new DelegateHandler((req, _) =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("artist/", StringComparison.Ordinal))
                return Json("""{"tags":[]}""");
            return Json($$"""
                {"recordings":[{"id":"{{RecordingMbid}}","title":"Unknown Track","length":200000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Indie Band"} }]}]}
                """);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Unknown Track", "Indie Band", "", 200, "", "");

        var resolution = await resolver.ResolveAsync(seed, null);
        var tags = await resolver.ResolveSeedTagsAsync(resolution);
        var prompt = ListenBrainzExplorePromptBuilder.Build(resolution.Seed.Artist, tags, "easy");

        Assert.Empty(tags);
        Assert.Equal("artist:(indie band):3:easy", prompt);
    }

    [Fact]
    public async Task GetArtistTags_CachesSuccessAndDoesNotCacheTransientFailure()
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json("""{"tags":[{"name":"rock","count":5}]}""");
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);

        var first = await resolver.GetArtistTagsAsync(ArtistMbid);
        var second = await resolver.GetArtistTagsAsync(ArtistMbid);
        var third = await resolver.GetArtistTagsAsync(ArtistMbid);

        Assert.Empty(first);
        Assert.Equal(["rock"], second);
        Assert.Equal(["rock"], third);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ResolveAsync_BreaksTagCountTiesDeterministicallyByRecordingMbidRegardlessOfOrder()
    {
        const string lowMbid = "11111111-1111-4111-8111-111111111111";
        const string highMbid = "99999999-9999-4999-8999-999999999999";
        var recLow = $$"""{"id":"{{lowMbid}}","title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Radiohead"} }],"tags":[{"name":"alt rock","count":5}]}""";
        var recHigh = $$"""{"id":"{{highMbid}}","title":"Karma Police","length":261000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Radiohead"} }],"tags":[{"name":"art rock","count":5}]}""";

        var seed = new YouTubeCatalogTrack("youtube", "s_0psMZ-xLA", "Karma Police", "Radiohead", "", 261, "", "");

        using var httpOrder1 = new HttpClient(new DelegateHandler((_, _) => Json($"{{\"recordings\":[{recLow},{recHigh}]}}")))
        { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache1 = new MemoryCache(new MemoryCacheOptions());
        var resolver1 = new MusicBrainzSeedArtistResolver(httpOrder1, cache1, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var result1 = await resolver1.ResolveAsync(seed, null);

        using var httpOrder2 = new HttpClient(new DelegateHandler((_, _) => Json($"{{\"recordings\":[{recHigh},{recLow}]}}")))
        { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache2 = new MemoryCache(new MemoryCacheOptions());
        var resolver2 = new MusicBrainzSeedArtistResolver(httpOrder2, cache2, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);
        var result2 = await resolver2.ResolveAsync(seed, null);

        Assert.Equal(lowMbid, result1.RecordingMbid);
        Assert.Equal(lowMbid, result2.RecordingMbid);
        Assert.Equal(["alt rock"], result1.RecordingTags);
        Assert.Equal(["alt rock"], result2.RecordingTags);
    }

    [Fact]
    public async Task GetArtistTags_ConcurrentColdCacheCallsIssueSingleHttpRequest()
    {
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Json("""{"tags":[{"name":"progressive metal","count":10}]}""");
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new MusicBrainzSeedArtistResolver(http, cache, new MusicBrainzRequestGate(), NullLogger<MusicBrainzSeedArtistResolver>.Instance);

        var tasks = new[]
        {
            resolver.GetArtistTagsAsync(ArtistMbid),
            resolver.GetArtistTagsAsync(ArtistMbid)
        };
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Equal(["progressive metal"], results[0]);
        Assert.Equal(["progressive metal"], results[1]);
    }

    [Fact]
    public void PromptBuilder_KeepsCallerPriorityTagsBeforeSortingForDeterministicCacheKey()
    {
        var prompt = ListenBrainzExplorePromptBuilder.Build(
            "Radiohead",
            ["synthpop", "krautrock", "shoegaze", "ambient", "alternative rock"],
            "easy");

        Assert.Equal("artist:(radiohead):3:easy tag:(krautrock):2 tag:(shoegaze):2 tag:(synthpop):2", prompt);
    }

    [Fact]
    public async Task RecommendationEndpoint_PropagatesResolvedMusicBrainzTagsToTrackRadioExplorePrompt()
    {
        var capturedQueries = new List<ListenBrainzExploreRadioQuery>();
        var playableCandidate = new YouTubeCatalogTrack(
            "youtube",
            "bbbbbbbbbbb",
            "Sea of Lies",
            "Symphony X",
            "The Divine Wings of Tragedy",
            342,
            "https://example.com/art.jpg",
            "http://localhost/api/catalog/stream/youtube/bbbbbbbbbbb");

        var seedTrack = new YouTubeCatalogTrack(
            "youtube",
            "aaaaaaaaaaa",
            "Pull Me Under",
            "Dream Theater",
            "Images and Words",
            494,
            "https://example.com/seed.jpg",
            "http://localhost/api/catalog/stream/youtube/aaaaaaaaaaa");

        using var mbHttp = new HttpClient(new DelegateHandler((req, _) =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("artist/", StringComparison.Ordinal))
                return Json("""{"tags":[{"name":"metal","count":10}]}""");
            return Json($$"""
                {"recordings":[{"id":"{{RecordingMbid}}","title":"Pull Me Under","length":494000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Dream Theater"} }],"tags":[{"name":"progressive metal","count":12},{"name":"progressive rock","count":8}]}]}
                """);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };

        var builder = WebApplication.CreateBuilder();
        var dbName = $"recs-seed-tags-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<ListenDbContext>(opt => opt.UseInMemoryDatabase(dbName));
        builder.Services.AddMemoryCache();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<MusicBrainzRequestGate>();
        builder.Services.AddSingleton(sp => new MusicBrainzSeedArtistResolver(
            mbHttp,
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<MusicBrainzRequestGate>(),
            NullLogger<MusicBrainzSeedArtistResolver>.Instance));
        builder.Services.AddSingleton<IOptions<ListenBrainzOptions>>(Options.Create(new ListenBrainzOptions
        {
            TrackRadioEnabled = true
        }));
        builder.Services.AddSingleton<IListenBrainzClient>(new CapturingExploreClient(capturedQueries,
        [
            new ListenBrainzExploreRadioTrack(CandidateMbid, "Sea of Lies", "Symphony X", "prompt")
        ]));
        builder.Services.AddSingleton<IListenBrainzTrackRadioSource>(new StubArtistRadioSource(
            new ListenBrainzTrackRadioSourceResult([])));
        builder.Services.AddSingleton<ITrackRadioCatalogLookup>(new StubCatalogLookup(playableCandidate));
        builder.Services.AddScoped<TrackRadioDiscoveryPipeline>();
        builder.Services.AddSingleton<TrackRadioBatchSelector>();
        builder.Services.AddSingleton<IYouTubeProvider>(new StubYouTubeProvider(seedTrack));
        builder.Services.AddScoped<DiscoveryRadarTagSelector>();
        builder.Services.AddScoped<DiscoveryRadarService>();
        builder.Services.AddScoped<RecommendationService>(sp => new RecommendationService(
            sp.GetRequiredService<ListenDbContext>(),
            sp.GetRequiredService<IYouTubeProvider>(),
            sp.GetRequiredService<IMemoryCache>(),
            NullLogger<RecommendationService>.Instance,
            sp.GetRequiredService<DiscoveryRadarService>()));

        await using var app = builder.Build();
        app.MapRecommendationEndpoints();

        var endpoint = Assert.Single(
            ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>(),
            r => r.RoutePattern.RawText == "/api/recommendations/track");

        using var scope = app.Services.CreateScope();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("D"))
            ], "test"))
        };
        httpContext.Request.Method = "GET";
        httpContext.Request.Scheme = "http";
        httpContext.Request.Host = new HostString("localhost");
        httpContext.Request.QueryString = new QueryString("?provider=youtube&externalId=aaaaaaaaaaa&limit=10");
        httpContext.Response.Body = new MemoryStream();

        await endpoint.RequestDelegate!(httpContext);

        Assert.Equal(StatusCodes.Status200OK, httpContext.Response.StatusCode);
        var query = Assert.Single(capturedQueries);
        Assert.Equal("artist:(dream theater):3:easy tag:(metal):2 tag:(progressive metal):2 tag:(progressive rock):2", query.Prompt);
        Assert.Equal("easy", query.Mode);
    }

    [Fact]
    public async Task RecommendationEndpoint_FallsBackToArtistRadioWhenExploreReturnsEmptyAndNoTagsExist()
    {
        var capturedQueries = new List<ListenBrainzExploreRadioQuery>();
        var artistRadioCandidate = new ListenBrainzResolvedTrackCandidate(
            new YouTubeCatalogTrack(
                "youtube",
                "ccccccccccc",
                "Trains",
                "Porcupine Tree",
                "In Absentia",
                356,
                "https://example.com/art.jpg",
                "http://localhost/api/catalog/stream/youtube/ccccccccccc"),
            CandidateMbid,
            "55555555-5555-4555-8555-555555555555",
            "Porcupine Tree",
            ArtistMbid,
            100,
            "listenbrainz-lb-radio");
        var seedTrack = new YouTubeCatalogTrack(
            "youtube",
            "aaaaaaaaaaa",
            "Windowpane",
            "Opeth",
            "Damnation",
            464,
            "https://example.com/seed.jpg",
            "http://localhost/api/catalog/stream/youtube/aaaaaaaaaaa");
        var artistRadio = new StubArtistRadioSource(new ListenBrainzTrackRadioSourceResult([artistRadioCandidate]));

        using var mbHttp = new HttpClient(new DelegateHandler((req, _) =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("artist/", StringComparison.Ordinal))
                return Json("""{"tags":[]}""");
            return Json($$"""
                {"recordings":[{"id":"{{RecordingMbid}}","title":"Windowpane","length":464000,"artist-credit":[{"artist":{"id":"{{ArtistMbid}}","name":"Opeth"} }]}]}
                """);
        })) { BaseAddress = new Uri("https://musicbrainz.org/ws/2/") };

        var builder = WebApplication.CreateBuilder();
        var dbName = $"recs-fallback-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<ListenDbContext>(opt => opt.UseInMemoryDatabase(dbName));
        builder.Services.AddMemoryCache();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<MusicBrainzRequestGate>();
        builder.Services.AddSingleton(sp => new MusicBrainzSeedArtistResolver(
            mbHttp,
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<MusicBrainzRequestGate>(),
            NullLogger<MusicBrainzSeedArtistResolver>.Instance));
        builder.Services.AddSingleton<IOptions<ListenBrainzOptions>>(Options.Create(new ListenBrainzOptions
        {
            TrackRadioEnabled = true
        }));
        builder.Services.AddSingleton<IListenBrainzClient>(new CapturingExploreClient(capturedQueries, []));
        builder.Services.AddSingleton<IListenBrainzTrackRadioSource>(artistRadio);
        builder.Services.AddSingleton<ITrackRadioCatalogLookup>(new StubCatalogLookup(null));
        builder.Services.AddScoped<TrackRadioDiscoveryPipeline>();
        builder.Services.AddSingleton<TrackRadioBatchSelector>();
        builder.Services.AddSingleton<IYouTubeProvider>(new StubYouTubeProvider(seedTrack));
        builder.Services.AddScoped<DiscoveryRadarTagSelector>();
        builder.Services.AddScoped<DiscoveryRadarService>();
        builder.Services.AddScoped<RecommendationService>(sp => new RecommendationService(
            sp.GetRequiredService<ListenDbContext>(),
            sp.GetRequiredService<IYouTubeProvider>(),
            sp.GetRequiredService<IMemoryCache>(),
            NullLogger<RecommendationService>.Instance,
            sp.GetRequiredService<DiscoveryRadarService>()));

        await using var app = builder.Build();
        app.MapRecommendationEndpoints();

        var endpoint = Assert.Single(
            ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>(),
            r => r.RoutePattern.RawText == "/api/recommendations/track");

        using var scope = app.Services.CreateScope();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("D"))
            ], "test"))
        };
        httpContext.Request.Method = "GET";
        httpContext.Request.Scheme = "http";
        httpContext.Request.Host = new HostString("localhost");
        httpContext.Request.QueryString = new QueryString("?provider=youtube&externalId=aaaaaaaaaaa&limit=10");
        httpContext.Response.Body = new MemoryStream();

        await endpoint.RequestDelegate!(httpContext);

        Assert.Equal(StatusCodes.Status200OK, httpContext.Response.StatusCode);
        var query = Assert.Single(capturedQueries);
        Assert.Equal("artist:(opeth):3:easy", query.Prompt);
        Assert.Equal(1, artistRadio.Calls);
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(callback(request, cancellationToken));
    }

    private sealed class CapturingExploreClient(
        List<ListenBrainzExploreRadioQuery> queries,
        IReadOnlyList<ListenBrainzExploreRadioTrack> tracks) : IListenBrainzClient
    {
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
            queries.Add(query);
            return Task.FromResult(tracks);
        }
    }

    private sealed class StubArtistRadioSource(ListenBrainzTrackRadioSourceResult result) : IListenBrainzTrackRadioSource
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

    private sealed class StubCatalogLookup(YouTubeCatalogTrack? playable) : ITrackRadioCatalogLookup
    {
        public Task<YouTubeCatalogTrack?> FindPlayableMatchAsync(
            string artist,
            string title,
            long? lengthMs,
            string baseUrl,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(playable);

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

    private sealed class StubYouTubeProvider(YouTubeCatalogTrack seed) : IYouTubeProvider
    {
        public Task<YouTubeCatalogTrack?> GetTrackByIdAsync(string videoId, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<YouTubeCatalogTrack?>(seed);

        public Task<IReadOnlyList<YouTubeCatalogTrack>> SearchAsync(string query, string baseUrl, int limit = 25, bool officialOnly = true, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<YouTubeCatalogTrack>>([]);

        public Task<IReadOnlyList<RecommendedAlbumResponse>> GetArtistAlbumsAsync(string artistName, string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecommendedAlbumResponse>>([]);
    }
}
