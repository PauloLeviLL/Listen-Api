namespace Listen.Api.Infrastructure.ListenBrainz;

public sealed class ListenBrainzRequestGate(
    TimeSpan minimumRequestInterval,
    TimeProvider? timeProvider = null)
{
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private DateTimeOffset _nextAllowedAt = DateTimeOffset.MinValue;

    public async Task WaitAsync(CancellationToken cancellationToken = default)
    {
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var delay = _nextAllowedAt - now;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, _timeProvider, cancellationToken);

            _nextAllowedAt = _timeProvider.GetUtcNow() + minimumRequestInterval;
        }
        finally
        {
            _mutex.Release();
        }
    }
}
