namespace Listen.Api.Infrastructure.Providers;

public sealed class YouTubeRateLimitCircuit(TimeProvider timeProvider)
{
    private readonly object _sync = new();
    private DateTimeOffset? _blockedUntil;

    public void Record(HttpResponseMessage response)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
            return;

        var retryAfter = response.Headers.RetryAfter;
        var until = retryAfter?.Delta is { } delta
            ? timeProvider.GetUtcNow() + delta
            : retryAfter?.Date;
        if (until is null)
            return;

        lock (_sync)
        {
            if (_blockedUntil is null || until > _blockedUntil)
                _blockedUntil = until;
        }
    }

    public bool TryGetRemaining(out TimeSpan remaining)
    {
        lock (_sync)
        {
            remaining = _blockedUntil is { } until ? until - timeProvider.GetUtcNow() : TimeSpan.Zero;
            if (remaining > TimeSpan.Zero)
                return true;

            _blockedUntil = null;
            remaining = TimeSpan.Zero;
            return false;
        }
    }
}

public sealed class YouTubeRateLimitCircuitHandler(YouTubeRateLimitCircuit circuit) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (circuit.TryGetRemaining(out var remaining))
            throw new YouTubeRateLimitCircuitOpenException(remaining);

        return SendAndObserveAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAndObserveAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        circuit.Record(response);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            circuit.TryGetRemaining(out var remaining);
            response.Dispose();
            throw new YouTubeRateLimitCircuitOpenException(remaining > TimeSpan.Zero ? remaining : null);
        }
        return response;
    }
}

public sealed class YouTubeRateLimitCircuitOpenException(TimeSpan? retryAfter)
    : HttpRequestException("YouTube is temporarily rate limited.")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
