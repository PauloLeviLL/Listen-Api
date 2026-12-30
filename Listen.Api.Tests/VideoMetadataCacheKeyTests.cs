using System.Net;
using System.Text;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class VideoMetadataCacheKeyTests
{
    private const string SampleVideoId = "dQw4w9WgXcQ";
    private const string OtherVideoId = "abcdefghijk";

    private static string BuildWatchHtml(string videoId, string title, string author, int lengthSeconds) =>
        """
        <!DOCTYPE html>
        <html>
        <head><title>__TITLE__ - YouTube</title><meta property="og:title" content="__TITLE__"><meta property="og:url" content="https://www.youtube.com/watch?v=__VIDEO_ID__"><meta property="og:type" content="video.other"></head>
        <body>
        <div id="player"></div>
        <script>ytcfg.set({"INNERTUBE_API_KEY":"fake","INNERTUBE_CONTEXT":{"client":{"hl":"en","gl":"US"}}});</script>
        <script>var ytInitialPlayerResponse = {"responseContext":{},"playabilityStatus":{"status":"OK"},"videoDetails":{"videoId":"__VIDEO_ID__","title":"__TITLE__","lengthSeconds":"__LENGTH__","channelId":"UCuAXFkgsw1L7xaCfnd5JJOw","shortDescription":"","thumbnail":{"thumbnails":[{"url":"https://i.ytimg.com/vi/__VIDEO_ID__/hqdefault.jpg","width":480,"height":360}]},"allowRatings":true,"viewCount":"1000","author":"__AUTHOR__","isPrivate":false,"isLiveContent":false},"microformat":{"playerMicroformatRenderer":{"publishDate":"2020-01-01","uploadDate":"2020-01-01"}}};</script>
        </body>
        </html>
        """
        .Replace("__VIDEO_ID__", videoId, StringComparison.Ordinal)
        .Replace("__TITLE__", title, StringComparison.Ordinal)
        .Replace("__AUTHOR__", author, StringComparison.Ordinal)
        .Replace("__LENGTH__", lengthSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void BuildVideoMetadataCacheKey_UsesV2ExcludesBaseUrlAndIsolatesVideoId()
    {
        var key = YouTubeProvider.BuildVideoMetadataCacheKey(SampleVideoId);

        Assert.StartsWith("yt:video-metadata:v2:", key, StringComparison.Ordinal);
        Assert.Equal($"yt:video-metadata:v2:{SampleVideoId}", key);
        Assert.DoesNotContain("http", key, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(key, YouTubeProvider.BuildVideoMetadataCacheKey($"  {SampleVideoId}  "));
        Assert.NotEqual(key, YouTubeProvider.BuildVideoMetadataCacheKey(OtherVideoId));
    }

    [Fact]
    public void RebindTrackStreamUrl_RebindsYouTubePreservesNonYouTubeMetadataAndImmutability()
    {
        var ytTrack = new YouTubeCatalogTrack("youtube", SampleVideoId, "Never Gonna Give You Up", "Rick Astley", string.Empty, 213, "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", "https://stale/stream");
        var deezerTrack = new YouTubeCatalogTrack("deezer", "123456", "Meta Only", "Artist", "Album", 190, "https://img/d.jpg", "https://stale/dz");

        var stored = YouTubeProvider.RebindTrackStreamUrl(ytTrack, string.Empty);
        var hostA = YouTubeProvider.RebindTrackStreamUrl(stored, "http://host-a");
        var hostB = YouTubeProvider.RebindTrackStreamUrl(stored, "https://host-b/");

        Assert.Equal(string.Empty, stored.StreamUrl);
        Assert.Equal($"http://host-a/api/catalog/stream/{SampleVideoId}", hostA.StreamUrl);
        Assert.Equal($"https://host-b/api/catalog/stream/{SampleVideoId}", hostB.StreamUrl);
        Assert.Equal(string.Empty, YouTubeProvider.RebindTrackStreamUrl(deezerTrack, "https://host-a").StreamUrl);

        Assert.Equal("Never Gonna Give You Up", hostA.Title);
        Assert.Equal("Rick Astley", hostA.Artist);
        Assert.Equal(213, hostA.DurationSeconds);
        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", hostA.ArtworkUrl);
        Assert.Equal("https://stale/stream", ytTrack.StreamUrl);
        Assert.Equal(string.Empty, stored.StreamUrl);
    }

    [Fact]
    public async Task GetTrackByIdAsync_InvalidOrEmptyVideoId_ReturnsNullWithoutHttpCalls()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        Assert.Null(await provider.GetTrackByIdAsync(string.Empty, "https://host-a"));
        Assert.Null(await provider.GetTrackByIdAsync("not-a-valid-id", "https://host-a"));
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task GetTrackByIdAsync_CacheHitAcrossDifferentHosts_RebindsWithoutMutatingCache()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var key = YouTubeProvider.BuildVideoMetadataCacheKey(SampleVideoId);
        var cached = new YouTubeCatalogTrack(
            "youtube",
            SampleVideoId,
            "Never Gonna Give You Up",
            "Rick Astley",
            string.Empty,
            213,
            "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg",
            string.Empty);
        cache.Set(key, cached, TimeSpan.FromHours(6));

        var hostA = await provider.GetTrackByIdAsync(SampleVideoId, "http://host-a");
        var hostB = await provider.GetTrackByIdAsync($"https://www.youtube.com/watch?v={SampleVideoId}", "https://host-b/");

        Assert.Equal(0, httpCalls);
        Assert.NotNull(hostA);
        Assert.NotNull(hostB);
        Assert.Equal($"http://host-a/api/catalog/stream/{SampleVideoId}", hostA!.StreamUrl);
        Assert.Equal($"https://host-b/api/catalog/stream/{SampleVideoId}", hostB!.StreamUrl);
        Assert.Equal(string.Empty, cached.StreamUrl);
    }

    [Fact]
    public async Task GetTrackByIdAsync_CacheMissStoresOriginIndependentEntryAndReusesAcrossHosts()
    {
        var httpCalls = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    BuildWatchHtml(SampleVideoId, "Rick Astley - Never Gonna Give You Up", "Rick Astley", 213),
                    Encoding.UTF8,
                    "text/html")
            });
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var first = await provider.GetTrackByIdAsync(SampleVideoId, "http://host-a");
        var callsAfterMiss = httpCalls;
        var second = await provider.GetTrackByIdAsync(SampleVideoId, "https://host-b");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal($"http://host-a/api/catalog/stream/{SampleVideoId}", first!.StreamUrl);
        Assert.Equal($"https://host-b/api/catalog/stream/{SampleVideoId}", second!.StreamUrl);
        Assert.True(callsAfterMiss > 0);
        Assert.Equal(callsAfterMiss, httpCalls);

        var key = YouTubeProvider.BuildVideoMetadataCacheKey(SampleVideoId);
        Assert.True(cache.TryGetValue(key, out YouTubeCatalogTrack? stored));
        Assert.NotNull(stored);
        Assert.Equal(string.Empty, stored!.StreamUrl);
    }

    [Fact]
    public async Task GetTrackByIdAsync_ConcurrentCallersWithDifferentHosts_ShareSingleFlightAndRebindPerHost()
    {
        var httpCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref httpCalls) == 1)
            {
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    BuildWatchHtml(SampleVideoId, "Rick Astley - Never Gonna Give You Up", "Rick Astley", 213),
                    Encoding.UTF8,
                    "text/html")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var callA = provider.GetTrackByIdAsync(SampleVideoId, "http://host-a");
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.GetTrackByIdAsync(SampleVideoId, "https://host-b");

        releaseFirstRequest.TrySetResult();
        var results = await Task.WhenAll(callA, callB);

        Assert.Equal(1, httpCalls);
        Assert.NotNull(results[0]);
        Assert.NotNull(results[1]);
        Assert.Equal($"http://host-a/api/catalog/stream/{SampleVideoId}", results[0]!.StreamUrl);
        Assert.Equal($"https://host-b/api/catalog/stream/{SampleVideoId}", results[1]!.StreamUrl);
    }

    [Fact]
    public async Task GetTrackByIdAsync_CancellingOneCaller_DoesNotCancelSecondCaller()
    {
        var httpCalls = 0;
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref httpCalls) == 1)
            {
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    BuildWatchHtml(SampleVideoId, "Rick Astley - Never Gonna Give You Up", "Rick Astley", 213),
                    Encoding.UTF8,
                    "text/html")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);
        using var ctsA = new CancellationTokenSource();

        var callA = provider.GetTrackByIdAsync(SampleVideoId, "http://host-a", ctsA.Token);
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var callB = provider.GetTrackByIdAsync(SampleVideoId, "https://host-b");

        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await callA);

        releaseFirstRequest.TrySetResult();
        var resultB = await callB;

        Assert.NotNull(resultB);
        Assert.Equal($"https://host-b/api/catalog/stream/{SampleVideoId}", resultB!.StreamUrl);
        Assert.Equal(1, httpCalls);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
