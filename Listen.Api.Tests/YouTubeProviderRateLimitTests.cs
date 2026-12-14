using System.Net;
using System.Net.Http.Headers;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace Listen.Api.Tests;

public sealed class YouTubeProviderRateLimitTests
{
    [Fact]
    public async Task CircuitHonorsRetryAfterDelta()
    {
        var clock = new ManualTimeProvider();
        var (circuit, error) = await SendRateLimitedResponseAsync(clock, response =>
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45)));

        Assert.Equal(YouTubeRateLimitSource.ProviderRetryAfter, error.RateLimitSource);
        Assert.True(circuit.TryGetRemaining(out var remaining));
        Assert.Equal(TimeSpan.FromSeconds(45), remaining);
    }

    [Fact]
    public async Task CircuitHonorsRetryAfterHttpDate()
    {
        var clock = new ManualTimeProvider();
        var requestedUntil = clock.GetUtcNow().AddMinutes(2);
        var (circuit, error) = await SendRateLimitedResponseAsync(clock, response =>
            response.Headers.RetryAfter = new RetryConditionHeaderValue(requestedUntil));

        Assert.Equal(YouTubeRateLimitSource.ProviderRetryAfter, error.RateLimitSource);
        Assert.True(circuit.TryGetRemaining(out var remaining));
        Assert.Equal(requestedUntil - clock.GetUtcNow(), remaining);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrInvalidRetryAfterUsesLocalBackoff(bool invalid)
    {
        var clock = new ManualTimeProvider();
        var (circuit, error) = await SendRateLimitedResponseAsync(clock, response =>
        {
            if (invalid)
                response.Headers.TryAddWithoutValidation("Retry-After", "not-a-date-or-delta");
        });

        Assert.Equal(YouTubeRateLimitSource.LocalBackoff, error.RateLimitSource);
        Assert.True(circuit.TryGetRemaining(out var remaining));
        Assert.Equal(TimeSpan.FromSeconds(30), remaining);
    }

    [Fact]
    public async Task CircuitRecoversAfterInjectedClockAdvances()
    {
        var clock = new ManualTimeProvider();
        var (circuit, _) = await SendRateLimitedResponseAsync(clock, response =>
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(10)));

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(circuit.TryGetRemaining(out var remaining));
        Assert.Equal(TimeSpan.Zero, remaining);
    }

    [Fact]
    public async Task OpenCircuitRejectsSearchIdManifestAndBothYtDlpPathsWithoutSendingOrStarting()
    {
        var calls = 0;
        var clock = new ManualTimeProvider();
        var circuit = new YouTubeRateLimitCircuit(clock);
        using (var blocked = new HttpResponseMessage(HttpStatusCode.TooManyRequests))
            circuit.Record(blocked);
        using var client = new HttpClient(new YouTubeRateLimitCircuitHandler(circuit)
        {
            InnerHandler = new CountingHandler(() => Interlocked.Increment(ref calls))
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["YtDlp:BinaryPath"] = "must-not-start-while-open",
            ["YtDlp:WorkDirectory"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        }).Build();
        var provider = CreateProvider(client, circuit, config);

        await Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.SearchAsync("artist song", "https://api.example"));
        await Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.GetTrackByIdAsync("abcdefghijk", "https://api.example"));
        await Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.GetAudioStreamUrlAsync("abcdefghijk"));
        await Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.TryExtractStreamUrlViaYtDlpAsync("abcdefghijk", CancellationToken.None));
        await Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.TryExtractConvertedMp3Async("abcdefghijk", CancellationToken.None));

        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task ManifestRateLimitDoesNotFallThroughToYtDlp()
    {
        var calls = 0;
        var circuit = new YouTubeRateLimitCircuit(new ManualTimeProvider());
        using var client = new HttpClient(new YouTubeRateLimitCircuitHandler(circuit)
        {
            InnerHandler = new StubHandler((_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(RateLimited(TimeSpan.FromSeconds(25)));
            })
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["YtDlp:BinaryPath"] = "must-not-start-after-manifest-429",
            ["YtDlp:WorkDirectory"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        }).Build();
        var provider = CreateProvider(client, circuit, config);

        var error = await Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.GetAudioStreamUrlAsync("abcdefghijk"));

        Assert.Equal(TimeSpan.FromSeconds(25), error.RetryAfter);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConcurrentDifferentIdsAlreadyStartedAreNotCancelledAndLaterCallsAreRefused()
    {
        var clock = new ManualTimeProvider();
        var circuit = new YouTubeRateLimitCircuit(clock);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new YouTubeRateLimitCircuitHandler(circuit)
        {
            InnerHandler = new StubHandler(async (_, _) =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call == 2)
                    bothStarted.TrySetResult();
                await release.Task;
                return call == 1
                    ? RateLimited(TimeSpan.FromSeconds(20))
                    : new HttpResponseMessage(HttpStatusCode.OK);
            })
        });

        var first = client.GetAsync("https://youtube.example/video/a");
        var second = client.GetAsync("https://youtube.example/video/b");
        await bothStarted.Task;
        release.SetResult();
        await Assert.ThrowsAsync<YouTubeRateLimitCircuitOpenException>(() => first);
        using var secondResponse = await second;
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(2, calls);
        await Assert.ThrowsAsync<YouTubeRateLimitCircuitOpenException>(() =>
            client.GetAsync("https://youtube.example/video/c"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task NonRateLimitErrorsArePreservedAndDoNotOpenCircuit()
    {
        var circuit = new YouTubeRateLimitCircuit(new ManualTimeProvider());
        using var client = new HttpClient(new YouTubeRateLimitCircuitHandler(circuit)
        {
            InnerHandler = new StubHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.BadGateway)))
        });

        using var response = await client.GetAsync("https://youtube.example");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.False(circuit.TryGetRemaining(out _));
    }

    [Fact]
    public async Task SameSeedRequestsShareInflightResolutionAndPropagateRateLimit()
    {
        var calls = 0;
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var circuit = new YouTubeRateLimitCircuit(new ManualTimeProvider());
        var handler = new YouTubeRateLimitCircuitHandler(circuit)
        {
            InnerHandler = new StubHandler(async (_, _) =>
            {
                Interlocked.Increment(ref calls);
                requestStarted.TrySetResult();
                await release.Task;
                return RateLimited(TimeSpan.FromSeconds(45));
            })
        };
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client, circuit);

        var first = Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.GetTrackByIdAsync("abcdefghijk", "https://api.example"));
        var second = Assert.ThrowsAsync<YouTubeTemporarilyUnavailableException>(() =>
            provider.GetTrackByIdAsync("abcdefghijk", "https://api.example"));
        await requestStarted.Task;
        release.SetResult();
        var errors = await Task.WhenAll(first, second);

        Assert.Equal(1, calls);
        Assert.All(errors, error => Assert.InRange(error.RetryAfter!.Value.TotalSeconds, 44.9, 45));
    }

    private static async Task<(YouTubeRateLimitCircuit Circuit, YouTubeRateLimitCircuitOpenException Error)> SendRateLimitedResponseAsync(
        TimeProvider clock,
        Action<HttpResponseMessage> configure)
    {
        var circuit = new YouTubeRateLimitCircuit(clock);
        var handler = new YouTubeRateLimitCircuitHandler(circuit)
        {
            InnerHandler = new StubHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                configure(response);
                return Task.FromResult(response);
            })
        };
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<YouTubeRateLimitCircuitOpenException>(() =>
            client.GetAsync("https://youtube.example"));
        Assert.NotNull(error.RetryAfter);
        return (circuit, error);
    }

    private static HttpResponseMessage RateLimited(TimeSpan retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
        return response;
    }

    private static YouTubeProvider CreateProvider(HttpClient client, YouTubeRateLimitCircuit circuit, IConfiguration? config = null) =>
        new(new MemoryCache(new MemoryCacheOptions()), new StubClientFactory(client), config, rateLimitCircuit: circuit);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

    private sealed class StubClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CountingHandler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
