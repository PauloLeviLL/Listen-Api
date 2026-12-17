using System.Net;
using System.Text;
using System.Text.Json;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class YouTubeAlbumTracklistRateLimitTests
{
    [Fact]
    public async Task OpenCircuitReturnsOrderedDeezerTracksWithoutAttemptingYouTubeSearches()
    {
        var clock = new ManualTimeProvider();
        var circuit = OpenCircuit(clock, TimeSpan.FromSeconds(45));
        var deezer = new RecordingHandler((_, _) => Task.FromResult(AlbumResponse()));
        var youtube = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var deezerClient = new HttpClient(deezer);
        using var youtubeClient = new HttpClient(new YouTubeRateLimitCircuitHandler(circuit) { InnerHandler = youtube });
        var provider = CreateProvider(deezerClient, youtubeClient, circuit);

        var result = await provider.GetAlbumTracksAsync("deezer", "1234", "The Example", "Long Play", "https://api.example");

        Assert.Equal("partial", result.Status);
        Assert.Equal(3, result.ExpectedTracks);
        Assert.Equal(new[] { "1001", "1002", "1003" }, result.Tracks.Select(track => track.ExternalId));
        Assert.Equal(new[] { "First Song", "Same Title", "Same Title" }, result.Tracks.Select(track => track.Title));
        Assert.Equal(new int?[] { 1, 2, 3 }, result.Tracks.Select(track => track.TrackNumber));
        Assert.Equal(new[] { "The Example", "Guest Artist", "The Example" }, result.Tracks.Select(track => track.Artist));
        Assert.All(result.Tracks, track =>
        {
            Assert.Equal("deezer", track.Provider);
            Assert.Equal(string.Empty, track.StreamUrl);
            Assert.Equal("Long Play", track.Album);
            Assert.Equal("https://images.example/album.jpg", track.ArtworkUrl);
        });
        Assert.Equal(0, youtube.Requests);
    }

    [Fact]
    public async Task RateLimitedTracklistIsNotCachedAndResolutionRetriesAfterCircuitRecovery()
    {
        var clock = new ManualTimeProvider();
        var circuit = OpenCircuit(clock, TimeSpan.FromSeconds(20));
        var deezer = new RecordingHandler((_, _) => Task.FromResult(AlbumResponse()));
        var youtube = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var deezerClient = new HttpClient(deezer);
        using var youtubeClient = new HttpClient(new YouTubeRateLimitCircuitHandler(circuit) { InnerHandler = youtube });
        var provider = CreateProvider(deezerClient, youtubeClient, circuit);

        var first = await provider.GetAlbumTracksAsync("deezer", "1234", "The Example", "Long Play", "https://api.example");
        Assert.Equal("partial", first.Status);
        Assert.Equal(0, youtube.Requests);

        clock.Advance(TimeSpan.FromSeconds(21));
        var recoveredAttempt = await provider.GetAlbumTracksAsync("deezer", "1234", "The Example", "Long Play", "https://api.example");

        Assert.Equal("partial", recoveredAttempt.Status);
        Assert.True(youtube.Requests > 0);
        Assert.Equal(2, deezer.Requests);
        Assert.All(recoveredAttempt.Tracks, track => Assert.Equal("deezer", track.Provider));
    }

    private static YouTubeProvider CreateProvider(HttpClient deezer, HttpClient youtube, YouTubeRateLimitCircuit circuit) =>
        new(new MemoryCache(new MemoryCacheOptions()), new StubClientFactory(deezer, youtube), rateLimitCircuit: circuit);

    private static YouTubeRateLimitCircuit OpenCircuit(TimeProvider clock, TimeSpan retryAfter)
    {
        var circuit = new YouTubeRateLimitCircuit(clock);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
        circuit.Record(response);
        return circuit;
    }

    private static HttpResponseMessage AlbumResponse()
    {
        var json = JsonSerializer.Serialize(new
        {
            nb_tracks = 3,
            cover_xl = "https://images.example/album.jpg",
            tracks = new
            {
                data = new[]
                {
                    DeezerTrack(1001, "First Song", "The Example", 201, 1),
                    DeezerTrack(1002, "Same Title", "Guest Artist", 202, 2),
                    DeezerTrack(1003, "Same Title", "The Example", 203, 3)
                }
            }
        });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static object DeezerTrack(long id, string title, string artist, int duration, int position) => new
    {
        id,
        title,
        duration,
        track_position = position,
        artist = new { name = artist }
    };

    private sealed class StubClientFactory(HttpClient deezer, HttpClient youtube) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == "Deezer" ? deezer : youtube;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return send(request, cancellationToken);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }
}
