using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Listen.Api.Tests;

public class PlaybackAlternativeResolverHardeningTests
{
    private static YouTubeSearchCandidate Candidate(
        string videoId,
        string title = "Heaven and Hell",
        string artist = "Black Sabbath",
        string channelTitle = "Black Sabbath - Topic",
        int durationSeconds = 418) =>
        new(
            Track: new YouTubeCatalogTrack(
                Provider: "youtube",
                ExternalId: videoId,
                Title: title,
                Artist: artist,
                Album: string.Empty,
                DurationSeconds: durationSeconds,
                ArtworkUrl: "https://img.test/cover.jpg",
                StreamUrl: string.Empty),
            ChannelId: $"UC{videoId}",
            ChannelTitle: channelTitle,
            Description: string.Empty,
            ViewCount: 0);

    private static PlaybackResolveAlternativesRequest Request(
        string provider = "youtube",
        string externalId = "primary0001",
        string? title = "Heaven and Hell",
        string? artist = "Black Sabbath",
        string? album = "Heaven and Hell",
        double? durationSeconds = 418,
        IReadOnlyList<string>? alreadyTried = null) =>
        new(provider, externalId, title, artist, album, durationSeconds, alreadyTried);

    [Fact]
    public async Task SingleFlight_CancellingFirstCaller_DoesNotCancelSecondCaller()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<YouTubeSearchCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedTokenCancelled = false;
        var calls = 0;

        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, sharedCt) =>
        {
            Interlocked.Increment(ref calls);
            sharedCt.Register(() => sharedTokenCancelled = true);
            started.TrySetResult();
            return release.Task;
        });

        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();

        var taskA = resolver.ResolveAsync(Request(), "https://api.test", ctsA.Token);
        await started.Task;
        var taskB = resolver.ResolveAsync(Request(), "https://api.test", ctsB.Token);

        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskA);
        Assert.False(sharedTokenCancelled);

        release.SetResult([Candidate("alt00000001")]);
        var responseB = await taskB;

        Assert.Equal(1, calls);
        Assert.Equal("alt00000001", Assert.Single(responseB.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task SingleFlight_CancellingSecondCaller_DoesNotCancelFirstCaller()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<YouTubeSearchCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
        {
            started.TrySetResult();
            return release.Task;
        });

        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();

        var taskA = resolver.ResolveAsync(Request(), "https://api.test", ctsA.Token);
        await started.Task;
        var taskB = resolver.ResolveAsync(Request(), "https://api.test", ctsB.Token);

        ctsB.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskB);

        release.SetResult([Candidate("alt00000002")]);
        var responseA = await taskA;
        Assert.Equal("alt00000002", Assert.Single(responseA.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task SingleFlight_LastCallerCancelled_CancelsSharedOperationAndCleansUpEntry()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var resolver = new PlaybackAlternativeResolver(
            cache,
            async (_, _, _, sharedCt) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    started.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, sharedCt);
                    }
                    catch (OperationCanceledException)
                    {
                        sharedCancelled.TrySetResult();
                        throw;
                    }
                }
                return [Candidate("altFresh001")];
            },
            searchTimeout: TimeSpan.FromMilliseconds(150));

        using var ctsA = new CancellationTokenSource();
        var taskA = resolver.ResolveAsync(Request(), "https://api.test", ctsA.Token);
        await started.Task;
        var inFlight = resolver.GetInFlightTaskForTest("Black Sabbath", "Heaven and Hell");
        Assert.NotNull(inFlight);
        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskA);

        // Last participant left: abandonment cancellation stops the shared operation and releases the slot.
        await sharedCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight!);
        var subsequent = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Equal(2, calls);
        Assert.Equal("altFresh001", Assert.Single(subsequent.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task SingleFlight_ExceptionDoesNotPoisonDictionary_NextCallRetries()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var calls = 0;

        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("boom");
            return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([Candidate("altRetry001")]);
        });

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(first.EmbedCandidates);

        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Equal(2, calls);
        Assert.Equal("altRetry001", Assert.Single(second.EmbedCandidates).VideoId);
    }

    [Fact]
    public void ValidateRequest_EnforcesExplicitPayloadLimits()
    {
        Assert.Null(PlaybackAlternativeResolver.ValidateRequest(Request(title: new string('a', 200))));
        Assert.NotNull(PlaybackAlternativeResolver.ValidateRequest(Request(title: new string('a', 201))));
        Assert.NotNull(PlaybackAlternativeResolver.ValidateRequest(Request(artist: new string('b', 201))));
        Assert.NotNull(PlaybackAlternativeResolver.ValidateRequest(Request(album: new string('c', 201))));

        var fiftyIds = Enumerable.Range(0, 50).Select(i => $"vid{i:D8}").ToArray();
        var fiftyOneIds = Enumerable.Range(0, 51).Select(i => $"vid{i:D8}").ToArray();
        Assert.Null(PlaybackAlternativeResolver.ValidateRequest(Request(alreadyTried: fiftyIds)));
        Assert.NotNull(PlaybackAlternativeResolver.ValidateRequest(Request(alreadyTried: fiftyOneIds)));
    }

    [Fact]
    public async Task CaseSensitiveVideoIds_AreTreatedAsDistinctCandidates()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var resolver = new PlaybackAlternativeResolver(cache, (_, _, _, _) =>
            Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                Candidate("alt00000001"),
                Candidate("ALT00000001"),
                Candidate("alt00000001")
            ]));

        var response = await resolver.ResolveAsync(Request(alreadyTried: ["not-a-valid-id"]), "https://api.test");
        Assert.Equal(["alt00000001", "ALT00000001"], response.EmbedCandidates.Select(c => c.VideoId).ToArray());
    }

    [Fact]
    public void CacheMerge_SmallerUpdateDoesNotDestroyFullGroup_AndMergesCompatibleCandidates()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        // Full group: primary + 4 alternatives
        cache.StoreCandidates([
            Candidate("primary0001"),
            Candidate("alt00000001"),
            Candidate("alt00000002"),
            Candidate("alt00000003"),
            Candidate("alt00000004")
        ]);

        // Smaller subsequent update with only 2 videos
        cache.StoreCandidates([
            Candidate("primary0001"),
            Candidate("alt00000005")
        ]);

        var alternatives = cache.GetAlternatives("primary0001", "Heaven and Hell", "Black Sabbath", 418);
        Assert.Equal(4, alternatives.Count);
        Assert.Equal(
            ["alt00000001", "alt00000002", "alt00000003", "alt00000004"],
            alternatives.Select(a => a.VideoId).ToArray());
    }

    [Fact]
    public void CacheMerge_SmallerFollowedByLarger_PreservesAndMergesUpToFour()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        cache.StoreCandidates([
            Candidate("primary0001"),
            Candidate("alt00000001")
        ]);

        cache.StoreCandidates([
            Candidate("primary0001"),
            Candidate("alt00000002"),
            Candidate("alt00000003")
        ]);

        var alternatives = cache.GetAlternatives("primary0001", "Heaven and Hell", "Black Sabbath", 418);
        Assert.Equal(3, alternatives.Count);
        Assert.Contains(alternatives, a => a.VideoId == "alt00000001");
        Assert.Contains(alternatives, a => a.VideoId == "alt00000002");
        Assert.Contains(alternatives, a => a.VideoId == "alt00000003");
    }

    [Fact]
    public async Task HttpEndpoint_ResolveAlternativesAndResolve_WorkOverRealPipeline()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<PlaybackEmbedCandidateCache>();
        builder.Services.AddSingleton(sp =>
            new PlaybackAlternativeResolver(
                sp.GetRequiredService<PlaybackEmbedCandidateCache>(),
                (_, _, _, _) => Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    Candidate("primary0001"),
                    Candidate("alt00000001"),
                    Candidate("alt00000002")
                ])));
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("api", _ =>
                RateLimitPartition.GetFixedWindowLimiter("test", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 100,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));
        });

        var app = builder.Build();
        app.UseRateLimiter();
        var apiGroup = app.MapGroup(string.Empty).RequireRateLimiting("api");
        apiGroup.MapPlaybackResolutionEndpoints();

        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            // Valid request -> 200 OK with alternatives
            var okRes = await client.PostAsJsonAsync("/api/playback/resolve-alternatives", Request());
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
            var okJson = await okRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("primary0001", okJson.GetProperty("externalId").GetString());
            Assert.Equal(2, okJson.GetProperty("embedCandidates").GetArrayLength());
            Assert.Equal("alt00000001", okJson.GetProperty("embedCandidates")[0].GetProperty("videoId").GetString());

            // Oversized title -> 400 Bad Request
            var badRes = await client.PostAsJsonAsync("/api/playback/resolve-alternatives", Request(title: new string('x', 201)));
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);

            // Incompatible provider -> 200 OK with empty embedCandidates
            var deezerRes = await client.PostAsJsonAsync("/api/playback/resolve-alternatives", Request(provider: "deezer"));
            Assert.Equal(HttpStatusCode.OK, deezerRes.StatusCode);
            var deezerJson = await deezerRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(0, deezerJson.GetProperty("embedCandidates").GetArrayLength());

            // Existing /api/playback/resolve remains intact
            var resolveRes = await client.PostAsJsonAsync(
                "/api/playback/resolve",
                new PlaybackResolveRequest("youtube", "primary0001", "Heaven and Hell", "Black Sabbath", null, 418, null));
            Assert.Equal(HttpStatusCode.OK, resolveRes.StatusCode);
            var resolveJson = await resolveRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("primary0001", resolveJson.GetProperty("embedVideoId").GetString());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
