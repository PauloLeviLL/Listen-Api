using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Infrastructure.Providers;

public enum YouTubeRateLimitSource
{
    ProviderRetryAfter,
    LocalBackoff
}

/// <summary>
/// Per-process admission policy for outbound YouTube operations. It does not cancel
/// operations that were admitted before a 429 response was observed.
/// </summary>
public sealed class YouTubeRateLimitCircuit(
    TimeProvider timeProvider,
    ILogger<YouTubeRateLimitCircuit>? logger = null)
{
    private static readonly TimeSpan LocalBackoffBase = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LocalBackoffMaximum = TimeSpan.FromMinutes(5);
    private readonly object _sync = new();
    private DateTimeOffset? _blockedUntil;
    private YouTubeRateLimitSource? _source;
    private int _localBackoffLevel;

    /// <summary>Runs only the synchronous operation-start portion under the admission lock.</summary>
    public T StartOrThrow<T>(string operation, Func<T> start)
    {
        lock (_sync)
        {
            if (GetRemainingUnderLock(out var remaining))
            {
                logger?.LogWarning("YouTube operation refused by open rate limit circuit. operation={Operation} source={Source} remainingSeconds={RemainingSeconds:F0}",
                    operation, _source, remaining.TotalSeconds);
                throw new YouTubeRateLimitCircuitOpenException(remaining, _source);
            }

            return start();
        }
    }

    public YouTubeRateLimitSource? Record(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return null;

        var now = timeProvider.GetUtcNow();
        DateTimeOffset until;
        YouTubeRateLimitSource source;
        TimeSpan duration;

        lock (_sync)
        {
            var retryAfter = ParseRetryAfter(response, now);
            if (retryAfter is { } providerUntil)
            {
                until = providerUntil;
                source = YouTubeRateLimitSource.ProviderRetryAfter;
                duration = until - now;
                _localBackoffLevel = 0;
            }
            else
            {
                var exponent = Math.Min(_localBackoffLevel, 4);
                var seconds = Math.Min(LocalBackoffBase.TotalSeconds * Math.Pow(2, exponent), LocalBackoffMaximum.TotalSeconds);
                duration = TimeSpan.FromSeconds(seconds);
                until = now + duration;
                source = YouTubeRateLimitSource.LocalBackoff;
                _localBackoffLevel = Math.Min(_localBackoffLevel + 1, 4);
            }

            if (_blockedUntil is { } active && active > until)
            {
                until = active;
                duration = active - now;
                source = _source ?? source;
            }

            var wasOpen = _blockedUntil is { } previous && previous > now;
            _blockedUntil = until;
            _source = source;
            if (!wasOpen)
            {
                logger?.LogWarning("YouTube rate limit circuit opened. source={Source} durationSeconds={DurationSeconds:F0}",
                    source, duration.TotalSeconds);
            }

            return source;
        }
    }

    public bool TryGetRemaining(out TimeSpan remaining)
    {
        lock (_sync)
            return GetRemainingUnderLock(out remaining);
    }

    private bool GetRemainingUnderLock(out TimeSpan remaining)
    {
        var now = timeProvider.GetUtcNow();
        if (_blockedUntil is { } until && until > now)
        {
            remaining = until - now;
            return true;
        }

        if (_blockedUntil is not null)
        {
            _blockedUntil = null;
            _source = null;
            logger?.LogInformation("YouTube rate limit circuit closed.");
        }

        remaining = TimeSpan.Zero;
        return false;
    }

    private static DateTimeOffset? ParseRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta && delta > TimeSpan.Zero)
            return now + delta;
        if (header?.Date is { } date && date > now)
            return date;

        if (response.Headers.TryGetValues("Retry-After", out var rawValues))
        {
            var raw = rawValues.FirstOrDefault();
            if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                return now + TimeSpan.FromSeconds(seconds);
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate)
                && parsedDate > now)
                return parsedDate;
        }

        return null;
    }
}

public sealed class YouTubeRateLimitCircuitHandler(
    YouTubeRateLimitCircuit circuit,
    ILogger<YouTubeRateLimitCircuitHandler>? logger = null) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await circuit.StartOrThrow("http", () => base.SendAsync(request, cancellationToken));
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var source = circuit.Record(response) ?? YouTubeRateLimitSource.LocalBackoff;
            circuit.TryGetRemaining(out var remaining);
            response.Dispose();
            logger?.LogWarning("YouTube HTTP request was rate limited. source={Source}", source);
            throw new YouTubeRateLimitCircuitOpenException(remaining, source);
        }

        return response;
    }
}

public sealed class YouTubeRateLimitCircuitOpenException(TimeSpan? retryAfter, YouTubeRateLimitSource? source = null)
    : HttpRequestException("YouTube is temporarily rate limited.")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public YouTubeRateLimitSource? RateLimitSource { get; } = source;
}
