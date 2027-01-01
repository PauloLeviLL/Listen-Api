using System.Net;
using System.Text;
using System.Text.Json;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace Listen.Api.Tests;

public class YouTubeDataApiAndFailoverDiscoveryTests
{
    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null)
                RequestedUris.Add(request.RequestUri);
            return responder(request, cancellationToken);
        }
    }

    private static IConfiguration WithApiKey(string? key) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(key is null
                ? []
                : new Dictionary<string, string?> { ["YouTube:ApiKey"] = key })
            .Build();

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
                Album: "Heaven and Hell",
                DurationSeconds: durationSeconds,
                ArtworkUrl: "https://img.test/cover.jpg",
                StreamUrl: string.Empty),
            ChannelId: $"UC{videoId}",
            ChannelTitle: channelTitle,
            Description: string.Empty,
            ViewCount: 0);

    private static PlaybackResolveAlternativesRequest Request() =>
        new("youtube", "primary0001", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["primary0001"]);

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string BuildSearchJson(params string[] videoIds) =>
        JsonSerializer.Serialize(new
        {
            items = videoIds.Select(id => new
            {
                id = new { videoId = id },
                snippet = new
                {
                    title = "Black Sabbath - Heaven And Hell",
                    channelId = $"UC{id}",
                    channelTitle = "Black Sabbath - Topic",
                    thumbnails = new { high = new { url = $"https://img.test/{id}.jpg" } }
                }
            })
        });

    [Fact]
    public async Task DataApi_EnforcesVideoEmbeddableTrue_MaxResults10_ParsesDuration_AndSplitsThirdPartyChannelTitle()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
            {
                const string searchJson = """
                {
                  "items": [
                    {
                      "id": { "videoId": "7WTnA_XvlGo" },
                      "snippet": {
                        "title": "Black Sabbath - Heaven And Hell",
                        "channelId": "UCwolfie",
                        "channelTitle": "Wolfie",
                        "thumbnails": { "high": { "url": "https://img.test/1.jpg" } }
                      }
                    },
                    {
                      "id": { "videoId": "blocked0001" },
                      "snippet": {
                        "title": "Black Sabbath - Heaven And Hell",
                        "channelId": "UCblocked",
                        "channelTitle": "Blocked",
                        "thumbnails": { "high": { "url": "https://img.test/2.jpg" } }
                      }
                    },
                    {
                      "id": { "videoId": "short000001" },
                      "snippet": {
                        "title": "Black Sabbath - Heaven And Hell",
                        "channelId": "UCshort",
                        "channelTitle": "Shorts",
                        "thumbnails": { "high": { "url": "https://img.test/3.jpg" } }
                      }
                    }
                  ]
                }
                """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(searchJson, Encoding.UTF8, "application/json")
                });
            }

            const string videosJson = """
            {
              "items": [
                {
                  "id": "7WTnA_XvlGo",
                  "contentDetails": { "duration": "PT7M0S" },
                  "status": { "embeddable": true },
                  "statistics": { "viewCount": "500000" }
                },
                {
                  "id": "blocked0001",
                  "contentDetails": { "duration": "PT6M58S" },
                  "status": { "embeddable": false }
                },
                {
                  "id": "short000001",
                  "contentDetails": { "duration": "PT30S" },
                  "status": { "embeddable": true }
                }
              ]
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(videosJson, Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        var client = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        Assert.True(client.IsConfigured);
        var result = await client.SearchEmbeddableVideosAsync(
            query: "Black Sabbath Heaven and Hell",
            expectedArtist: "Black Sabbath",
            baseUrl: "https://api.test",
            maxResults: 50);

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithCandidates, result.Status);
        Assert.Equal(2, handler.RequestedUris.Count);
        var searchQuery = handler.RequestedUris[0].Query;
        Assert.Contains("type=video", searchQuery, StringComparison.Ordinal);
        Assert.Contains("videoEmbeddable=true", searchQuery, StringComparison.Ordinal);
        Assert.Contains("maxResults=10", searchQuery, StringComparison.Ordinal);

        var single = Assert.Single(result.Candidates);
        Assert.Equal("7WTnA_XvlGo", single.Track.ExternalId);
        Assert.Equal("Black Sabbath", single.Track.Artist);
        Assert.Equal("Heaven And Hell", single.Track.Title);
        Assert.Equal(420, single.Track.DurationSeconds);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task DataApi_HttpFailuresAndRateLimit_ReturnEmptyAndFallbackWorks(HttpStatusCode errorStatus)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(errorStatus)));

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalled = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _) =>
            {
                fallbackCalled++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    new YouTubeSearchCandidate(
                        new YouTubeCatalogTrack("youtube", "fallback001", "Heaven and Hell", "Black Sabbath", "", 418, "", ""),
                        "UC1",
                        "Wolfie",
                        "",
                        1000)
                ]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var response = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test");

        Assert.True(fallbackCalled >= 1);
        Assert.Equal("fallback001", Assert.Single(response.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task HeavenAndHell_2021Remaster_MatchesOtherRemastersAndThirdPartyStudioUploads_AndRanksExactVersionFirst()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _) => Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                new YouTubeSearchCandidate(
                    new YouTubeCatalogTrack("youtube", "5FRA7UXlGu8", "Heaven and Hell (2021 Remaster)", "Black Sabbath", "", 418, "", ""),
                    "UCtopic", "Black Sabbath - Topic", "", 1_000_000),
                new YouTubeSearchCandidate(
                    new YouTubeCatalogTrack("youtube", "7WTnA_XvlGo", "Black Sabbath - Heaven And Hell", "Wolfie", "", 420, "", ""),
                    "UCwolfie", "Wolfie", "", 500_000),
                new YouTubeSearchCandidate(
                    new YouTubeCatalogTrack("youtube", "6fgaBMFi1oc", "Heaven and Hell (2007 Remaster)", "Black Sabbath", "", 419, "", ""),
                    "UCtopic", "Black Sabbath - Topic", "", 800_000),
                new YouTubeSearchCandidate(
                    new YouTubeCatalogTrack("youtube", "liveWacken1", "Heaven and Hell (Live at Wacken)", "Black Sabbath", "", 430, "", ""),
                    "UClive", "Metal Live", "", 200_000),
                new YouTubeSearchCandidate(
                    new YouTubeCatalogTrack("youtube", "coverLesson", "Heaven and Hell Guitar Cover", "Black Sabbath", "", 418, "", ""),
                    "UCcov", "Guitarist", "", 50_000)
            ]),
            memoryCache: memory);

        var response = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest(
                Provider: "youtube",
                ExternalId: "5FRA7UXlGu8",
                Title: "Heaven and Hell (2021 Remaster)",
                Artist: "Black Sabbath",
                Album: "Heaven and Hell",
                DurationSeconds: 418,
                VideoIdsAlreadyTried: ["5FRA7UXlGu8"]),
            "https://api.test");

        Assert.Equal(2, response.EmbedCandidates.Count);
        Assert.Equal("6fgaBMFi1oc", response.EmbedCandidates[0].VideoId);
        Assert.Equal("7WTnA_XvlGo", response.EmbedCandidates[1].VideoId);
        Assert.All(response.EmbedCandidates, c => Assert.Null(c.Embeddable));
    }

    [Fact]
    public async Task ControlledAdditionalRound_ExecutesVariedSecondQuery_AndStopsAtMaxTwoRounds()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var executedQueries = new List<string>();

        var resolver = new PlaybackAlternativeResolver(
            cache,
            (query, _, _, _, _) =>
            {
                executedQueries.Add(query);
                if (executedQueries.Count == 1)
                {
                    return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                        new YouTubeSearchCandidate(
                            new YouTubeCatalogTrack("youtube", "round1Vid01", "Heaven and Hell (2021 Remaster)", "Black Sabbath", "", 418, "", ""),
                            "UC1", "Black Sabbath - Topic", "", 10_000)
                    ]);
                }

                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    new YouTubeSearchCandidate(
                        new YouTubeCatalogTrack("youtube", "round2Vid01", "Black Sabbath - Heaven And Hell (Official Audio)", "ClassicRock", "", 419, "", ""),
                        "UC2", "ClassicRock", "", 20_000)
                ]);
            },
            memoryCache: memory);

        // Round 1 returns round1Vid01
        var first = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell (2021 Remaster)", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test");
        Assert.Equal("round1Vid01", Assert.Single(first.EmbedCandidates).VideoId);
        Assert.Single(executedQueries);

        // Client tries round1Vid01 and it also fails -> Round 2 runs with varied query
        var second = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell (2021 Remaster)", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8", "round1Vid01"]),
            "https://api.test");
        Assert.Equal("round2Vid01", Assert.Single(second.EmbedCandidates).VideoId);
        Assert.Equal(2, executedQueries.Count);
        Assert.NotEqual(executedQueries[0], executedQueries[1]);

        // Client tries round2Vid01 and calls again -> strictly capped at 2 rounds (no 3rd search!)
        var third = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell (2021 Remaster)", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8", "round1Vid01", "round2Vid01"]),
            "https://api.test");
        Assert.Empty(third.EmbedCandidates);
        Assert.Equal(2, executedQueries.Count);
    }

    [Fact]
    public async Task DataApi_NetworkException_FallsBackToSecondarySearch()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Simulated network outage"));

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalled = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _) =>
            {
                fallbackCalled++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    new YouTubeSearchCandidate(
                        new YouTubeCatalogTrack("youtube", "netFallbk01", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, "", ""),
                        "UCtopic",
                        "Black Sabbath - Topic",
                        "",
                        10_000)
                ]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var response = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test");

        Assert.Equal(1, fallbackCalled);
        Assert.Equal("netFallbk01", Assert.Single(response.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task DataApi_MalformedJson_FallsBackToSecondarySearch()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{ invalid json", Encoding.UTF8, "application/json")
            }));

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalled = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _) =>
            {
                fallbackCalled++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    new YouTubeSearchCandidate(
                        new YouTubeCatalogTrack("youtube", "jsonFllbk01", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, "", ""),
                        "UCtopic",
                        "Black Sabbath - Topic",
                        "",
                        10_000)
                ]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var response = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test");

        Assert.Equal(1, fallbackCalled);
        Assert.Equal("jsonFllbk01", Assert.Single(response.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task DataApi_Timeout_FallsBackWithFreshToken()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalled = 0;
        var fallbackTokenWasCancelled = true;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _, ct) =>
            {
                fallbackCalled++;
                fallbackTokenWasCancelled = ct.IsCancellationRequested;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    new YouTubeSearchCandidate(
                        new YouTubeCatalogTrack("youtube", "timeFllbk01", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, "", ""),
                        "UCtopic",
                        "Black Sabbath - Topic",
                        "",
                        10_000)
                ]);
            },
            searchTimeout: TimeSpan.FromMilliseconds(150),
            dataApiClient: dataApi,
            memoryCache: memory);

        var response = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test");

        Assert.Equal(1, fallbackCalled);
        Assert.False(fallbackTokenWasCancelled);
        Assert.Equal("timeFllbk01", Assert.Single(response.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesAndDoesNotSwallowOrFallback()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalled = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _) =>
            {
                fallbackCalled++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        using var callerCts = new CancellationTokenSource();
        var resolveTask = resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test",
            callerCts.Token);

        await started.Task;
        callerCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolveTask);
        Assert.Equal(0, fallbackCalled);
    }

    [Fact]
    public async Task DataApi_AndFallbackBothFail_ReturnsEmptyWithoutRecordingRoundCompleted()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Simulated Data API outage"));

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalls = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _) =>
            {
                fallbackCalls++;
                if (fallbackCalls == 1)
                    throw new HttpRequestException("Simulated fallback outage");

                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([
                    new YouTubeSearchCandidate(
                        new YouTubeCatalogTrack("youtube", "recover0001", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, "", ""),
                        "UCtopic",
                        "Black Sabbath - Topic",
                        "",
                        10_000)
                ]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var first = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test");
        Assert.Empty(first.EmbedCandidates);
        Assert.Equal(1, fallbackCalls);

        // Second call retries because the failed round was not recorded as completed.
        var second = await resolver.ResolveAsync(
            new PlaybackResolveAlternativesRequest("youtube", "5FRA7UXlGu8", "Heaven and Hell", "Black Sabbath", "Heaven and Hell", 418, ["5FRA7UXlGu8"]),
            "https://api.test");
        Assert.Equal(2, fallbackCalls);
        Assert.Equal("recover0001", Assert.Single(second.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task SingleFlight_OneCallerCancels_OtherCallerStillReceivesSharedResult()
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
    public async Task SingleFlight_AllCallersCancel_CancelsSharedOperationAndAllowsFreshRetry()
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
            searchTimeout: TimeSpan.FromSeconds(5));

        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();
        var taskA = resolver.ResolveAsync(Request(), "https://api.test", ctsA.Token);
        await started.Task;
        var taskB = resolver.ResolveAsync(Request(), "https://api.test", ctsB.Token);

        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskA);
        Assert.False(sharedCancelled.Task.IsCompleted);

        ctsB.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskB);
        await sharedCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var retry = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Equal(2, calls);
        Assert.Equal("altFresh001", Assert.Single(retry.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task DataApi_HttpClientTimeout_DoesNotCancelCaller_AndFallbackReceivesUsableBudget()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalled = 0;
        var fallbackTokenCancelledAtStart = true;
        var fallbackCompleted = false;
        using var callerCts = new CancellationTokenSource();
        var resolver = new PlaybackAlternativeResolver(
            cache,
            async (_, _, _, _, ct) =>
            {
                Interlocked.Increment(ref fallbackCalled);
                fallbackTokenCancelledAtStart = ct.IsCancellationRequested;
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                fallbackCompleted = true;
                return [Candidate("httpTmo0001")];
            },
            searchTimeout: TimeSpan.FromSeconds(2),
            dataApiClient: dataApi,
            memoryCache: memory);

        var response = await resolver.ResolveAsync(Request(), "https://api.test", callerCts.Token);

        Assert.False(callerCts.IsCancellationRequested);
        Assert.Equal(1, fallbackCalled);
        Assert.False(fallbackTokenCancelledAtStart);
        Assert.True(fallbackCompleted);
        Assert.Equal("httpTmo0001", Assert.Single(response.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task DataApi_PhaseTimeout_LeavesBudgetForFallbackWithinSharedLimit()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalled = 0;
        var fallbackCompleted = false;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var resolver = new PlaybackAlternativeResolver(
            cache,
            async (_, _, _, _, ct) =>
            {
                Interlocked.Increment(ref fallbackCalled);
                await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
                fallbackCompleted = true;
                return [Candidate("phaseFbk001")];
            },
            searchTimeout: TimeSpan.FromMilliseconds(1200),
            dataApiClient: dataApi,
            memoryCache: memory);

        var response = await resolver.ResolveAsync(Request(), "https://api.test");
        stopwatch.Stop();

        Assert.Equal(1, fallbackCalled);
        Assert.True(fallbackCompleted);
        Assert.Equal("phaseFbk001", Assert.Single(response.EmbedCandidates).VideoId);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(1200),
            $"Search operation exceeded shared budget: {stopwatch.Elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task DataApi_VideosListHttpFailure_ReturnsEmptyAndResolverFallsBack()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("details0001")));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var direct = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test",
            maxResults: 10);
        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, direct.Status);
        Assert.Empty(direct.Candidates);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var fallbackCalled = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _, ct) =>
            {
                Interlocked.Increment(ref fallbackCalled);
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([Candidate("fallbackV01")]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var response = await resolver.ResolveAsync(Request(), "https://api.test");

        Assert.Equal(1, fallbackCalled);
        Assert.Equal("fallbackV01", Assert.Single(response.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task DataApi_VideosListMissingCandidate_RejectsUnenrichedCandidate()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("7WTnA_XvlGo", "missingV001")));

            const string videosJson = """
            {
              "items": [
                {
                  "id": "7WTnA_XvlGo",
                  "contentDetails": { "duration": "PT7M0S" },
                  "status": { "embeddable": true },
                  "statistics": { "viewCount": "500000" }
                }
              ]
            }
            """;
            return Task.FromResult(JsonResponse(videosJson));
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithCandidates, result.Status);
        var single = Assert.Single(result.Candidates);
        Assert.Equal("7WTnA_XvlGo", single.Track.ExternalId);
    }

    [Fact]
    public async Task DataApi_CandidateWithoutConfirmedEmbeddableStatus_IsRejected()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("noStatus001", "valid000001")));

            const string videosJson = """
            {
              "items": [
                {
                  "id": "noStatus001",
                  "contentDetails": { "duration": "PT7M0S" },
                  "status": { "privacyStatus": "public" }
                },
                {
                  "id": "valid000001",
                  "contentDetails": { "duration": "PT7M0S" },
                  "status": { "embeddable": true }
                }
              ]
            }
            """;
            return Task.FromResult(JsonResponse(videosJson));
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithCandidates, result.Status);
        var single = Assert.Single(result.Candidates);
        Assert.Equal("valid000001", single.Track.ExternalId);
    }

    [Fact]
    public async Task DataApi_CandidateWithoutValidDuration_IsRejected()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("noDur000001", "badDur00001", "valid000001")));

            const string videosJson = """
            {
              "items": [
                {
                  "id": "noDur000001",
                  "status": { "embeddable": true }
                },
                {
                  "id": "badDur00001",
                  "contentDetails": { "duration": "not-a-duration" },
                  "status": { "embeddable": true }
                },
                {
                  "id": "valid000001",
                  "contentDetails": { "duration": "PT7M0S" },
                  "status": { "embeddable": true }
                }
              ]
            }
            """;
            return Task.FromResult(JsonResponse(videosJson));
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithCandidates, result.Status);
        var single = Assert.Single(result.Candidates);
        Assert.Equal("valid000001", single.Track.ExternalId);
    }

    [Fact]
    public async Task DataApi_DetailsFailureWithFallbackFailure_DoesNotRecordRound_AndNextRequestRetries()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("details0001")));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalls = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _, ct) =>
            {
                if (Interlocked.Increment(ref fallbackCalls) == 1)
                    throw new HttpRequestException("Simulated fallback outage");

                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([Candidate("retryAlt001")]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(first.EmbedCandidates);
        Assert.Equal(1, fallbackCalls);

        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Equal(2, fallbackCalls);
        Assert.Equal("retryAlt001", Assert.Single(second.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task DataApi_SearchHttp503_FallbackReturnsEmpty_DoesNotRecordRoundAndNextRequestRetries()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalls = 0;
        var fallbackQueries = new List<string>();
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (query, _, _, _, _) =>
            {
                fallbackCalls++;
                fallbackQueries.Add(query);
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(first.EmbedCandidates);
        Assert.Equal(1, fallbackCalls);

        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(second.EmbedCandidates);
        Assert.Equal(2, fallbackCalls);
        Assert.Equal(fallbackQueries[0], fallbackQueries[1]);
    }

    [Fact]
    public async Task DataApi_VideosListHttp503_FallbackReturnsEmpty_DoesNotRecordRoundAndNextRequestRetries()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("details0001")));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalls = 0;
        var fallbackQueries = new List<string>();
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (query, _, _, _, _) =>
            {
                fallbackCalls++;
                fallbackQueries.Add(query);
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(first.EmbedCandidates);
        Assert.Equal(1, fallbackCalls);

        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(second.EmbedCandidates);
        Assert.Equal(2, fallbackCalls);
        Assert.Equal(fallbackQueries[0], fallbackQueries[1]);
    }

    [Fact]
    public async Task DataApi_VideosListMalformedJson_RejectsCandidateAndClassifiesRecoverableFailure()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("details0001")));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{ invalid json", Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        var direct = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, direct.Status);
        Assert.Empty(direct.Candidates);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var fallbackCalls = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _, _) =>
            {
                fallbackCalls++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(first.EmbedCandidates);
        Assert.Equal(1, fallbackCalls);

        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(second.EmbedCandidates);
        Assert.Equal(2, fallbackCalls);
    }

    [Fact]
    public async Task DataApi_IncompleteEnrichmentResponse_IsClassifiedAsRecoverableFailure()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("details0001")));
            return Task.FromResult(JsonResponse("""{"items":[]}"""));
        });

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_EmptySuccessWithEmptyFallback_RecordsRoundCompleted()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""{"items":[]}""")));

        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalls = 0;
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (_, _, _, _, _) =>
            {
                fallbackCalls++;
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(first.EmbedCandidates);
        Assert.Equal(2, fallbackCalls);

        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(second.EmbedCandidates);
        Assert.Equal(2, fallbackCalls);
    }

    [Fact]
    public async Task SharedTimeout_DuringFallback_CancelsFallbackAndDoesNotRecordRound()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var resolver = new PlaybackAlternativeResolver(
            cache,
            async (_, _, _, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    started.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled.TrySetResult();
                        throw;
                    }
                }

                return [Candidate("timeoutRt01")];
            },
            searchTimeout: TimeSpan.FromMilliseconds(400));

        var task = resolver.ResolveAsync(Request(), "https://api.test");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(task.IsCompleted);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var response = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(response.EmbedCandidates);
        Assert.Equal(1, calls);

        var retry = await resolver.ResolveAsync(Request(), "https://api.test").WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, calls);
        Assert.Equal("timeoutRt01", Assert.Single(retry.EmbedCandidates).VideoId);
    }

    [Fact]
    public async Task SharedTimeout_NonCooperativeOperation_ReleasesCallerAndAllowsFreshOperation()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<IReadOnlyList<YouTubeSearchCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var resolver = new PlaybackAlternativeResolver(
            cache,
            async (_, _, _, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstStarted.TrySetResult();
                    var stale = await releaseFirst.Task;
                    firstFinished.TrySetResult();
                    return stale;
                }

                return [Candidate("freshNonCp1")];
            },
            searchTimeout: TimeSpan.FromMilliseconds(250));

        var firstTask = resolver.ResolveAsync(Request(), "https://api.test");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var firstResponse = await firstTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(firstResponse.EmbedCandidates);
        Assert.Equal(1, calls);

        var secondResponse = await resolver.ResolveAsync(Request(), "https://api.test").WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, calls);
        Assert.Equal("freshNonCp1", Assert.Single(secondResponse.EmbedCandidates).VideoId);

        releaseFirst.TrySetResult([Candidate("staleNonCp1")]);
        await firstFinished.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task DataApi_SearchEmptyItems_IsCompletedWithoutCandidates()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""{"items":[]}""")));
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithoutCandidates, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_SearchInvalidEmptyObjectItem_IsRecoverableFailure()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""{"items":[{}]}""")));
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_SearchNonObjectItemsOnly_IsRecoverableFailure()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""{"items":[42,"text",null]}""")));
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_SearchNumericVideoId_IsRecoverableFailureWithoutException()
    {
        const string searchJson = """
        {
          "items": [
            {
              "id": { "videoId": 12345 },
              "snippet": {
                "title": "Black Sabbath - Heaven And Hell",
                "channelId": "UC1",
                "channelTitle": "Black Sabbath - Topic"
              }
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(searchJson)));
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_SearchNumericTitle_IsRecoverableFailureWithoutException()
    {
        const string searchJson = """
        {
          "items": [
            {
              "id": { "videoId": "7WTnA_XvlGo" },
              "snippet": {
                "title": 12345,
                "channelId": "UC1",
                "channelTitle": "Black Sabbath - Topic"
              }
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(searchJson)));
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_VideosListNumericId_IsRecoverableFailureWithoutException()
    {
        const string detailsJson = """
        {
          "items": [
            {
              "id": 12345,
              "contentDetails": { "duration": "PT7M0S" },
              "status": { "embeddable": true }
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("details0001")));
            return Task.FromResult(JsonResponse(detailsJson));
        });
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_VideosListNumericViewCount_DoesNotThrowAndKeepsCandidate()
    {
        const string detailsJson = """
        {
          "items": [
            {
              "id": "7WTnA_XvlGo",
              "contentDetails": { "duration": "PT7M0S" },
              "status": { "embeddable": true },
              "statistics": { "viewCount": 12345 }
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("7WTnA_XvlGo")));
            return Task.FromResult(JsonResponse(detailsJson));
        });
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithCandidates, result.Status);
        var single = Assert.Single(result.Candidates);
        Assert.Equal("7WTnA_XvlGo", single.Track.ExternalId);
        Assert.Equal(0, single.ViewCount);
    }

    [Theory]
    [InlineData("\"PT99999999999999999999H\"")]
    [InlineData("99999999999999999999")]
    public async Task DataApi_VideosListUnsafeDurationValue_IsRecoverableFailureWithoutOverflow(
        string durationJson)
    {
        var detailsJson =
            "{\"items\":[{\"id\":\"7WTnA_XvlGo\",\"contentDetails\":{\"duration\":" +
            durationJson +
            "},\"status\":{\"embeddable\":true}}]}";
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("7WTnA_XvlGo")));
            return Task.FromResult(JsonResponse(detailsJson));
        });
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.RecoverableFailure, result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task DataApi_VideosListValidCandidateAlongsideInvalidItem_KeepsValidCandidate()
    {
        const string detailsJson = """
        {
          "items": [
            42,
            {
              "id": "7WTnA_XvlGo",
              "contentDetails": { "duration": "PT7M0S" },
              "status": { "embeddable": true },
              "statistics": { "viewCount": "500000" }
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(BuildSearchJson("7WTnA_XvlGo")));
            return Task.FromResult(JsonResponse(detailsJson));
        });
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithCandidates, result.Status);
        var single = Assert.Single(result.Candidates);
        Assert.Equal("7WTnA_XvlGo", single.Track.ExternalId);
    }

    [Fact]
    public async Task DataApi_SearchInvalidItemAlongsideValidCandidate_KeepsValidCandidate()
    {
        const string searchJson = """
        {
          "items": [
            {},
            {
              "id": { "videoId": "7WTnA_XvlGo" },
              "snippet": {
                "title": "Black Sabbath - Heaven And Hell",
                "channelId": "UC1",
                "channelTitle": "Black Sabbath - Topic"
              }
            }
          ]
        }
        """;
        const string detailsJson = """
        {
          "items": [
            {
              "id": "7WTnA_XvlGo",
              "contentDetails": { "duration": "PT7M0S" },
              "status": { "embeddable": true }
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/youtube/v3/search", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(searchJson));
            return Task.FromResult(JsonResponse(detailsJson));
        });
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));

        var result = await dataApi.SearchEmbeddableVideosAsync(
            "Black Sabbath Heaven and Hell",
            "Black Sabbath",
            "https://api.test");

        Assert.Equal(YouTubeDataApiSearchStatus.CompletedWithCandidates, result.Status);
        var single = Assert.Single(result.Candidates);
        Assert.Equal("7WTnA_XvlGo", single.Track.ExternalId);
    }

    [Fact]
    public async Task DataApi_StructurallyInvalidSearchResponse_DoesNotRecordRoundAndNextRequestRetries()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse("""{"items":[{}]}""")));
        using var http = new HttpClient(handler);
        var dataApi = new YouTubeDataApiSearchClient(http, WithApiKey("test-placeholder-token"));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new PlaybackEmbedCandidateCache(memory);

        var fallbackCalls = 0;
        var fallbackQueries = new List<string>();
        var resolver = new PlaybackAlternativeResolver(
            cache,
            (query, _, _, _, _) =>
            {
                fallbackCalls++;
                fallbackQueries.Add(query);
                return Task.FromResult<IReadOnlyList<YouTubeSearchCandidate>>([]);
            },
            dataApiClient: dataApi,
            memoryCache: memory);

        var first = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(first.EmbedCandidates);
        Assert.Equal(1, fallbackCalls);

        var second = await resolver.ResolveAsync(Request(), "https://api.test");
        Assert.Empty(second.EmbedCandidates);
        Assert.Equal(2, fallbackCalls);
        Assert.Equal(fallbackQueries[0], fallbackQueries[1]);
    }
}
