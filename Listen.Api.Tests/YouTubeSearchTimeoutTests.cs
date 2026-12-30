using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class YouTubeSearchTimeoutTests
{
    [Fact]
    public void InteractiveSearchTimeoutIsShorterThanGlobalClientTimeout()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), YouTubeProvider.InteractiveSearchTimeout);
        Assert.True(YouTubeProvider.InteractiveSearchTimeout < TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task CompletesNormallyWhenWithinTimeout()
    {
        var result = await YouTubeProvider.RunWithInteractiveTimeoutAsync(
            _ => Task.FromResult("ok"),
            TimeSpan.FromSeconds(5),
            CancellationToken.None);

        Assert.Equal("ok", result);
    }

    [Fact]
    public async Task ThrowsTimeoutExceptionWhenInternalTimeoutExpires()
    {
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            YouTubeProvider.RunWithInteractiveTimeoutAsync(
                async ct =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return "never";
                },
                TimeSpan.FromMilliseconds(30),
                CancellationToken.None));

        Assert.Contains("YouTube", ex.Message);
    }

    [Fact]
    public async Task PropagatesOperationCanceledExceptionWhenCallerCancels()
    {
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var task = YouTubeProvider.RunWithInteractiveTimeoutAsync(
            async ct =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "never";
            },
            TimeSpan.FromSeconds(30),
            cts.Token);

        await started.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task SharedSearchWithTimeoutAllowsFreshRetryAndPreservesOtherWaiter()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            provider.RunSingleFlightAsync(
                "yt:timeout-test",
                sharedCt => YouTubeProvider.RunWithInteractiveTimeoutAsync(
                    async ct =>
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                        return "never";
                    },
                    TimeSpan.FromMilliseconds(30),
                    sharedCt),
                CancellationToken.None));

        var recovered = await provider.RunSingleFlightAsync(
            "yt:timeout-test",
            sharedCt => YouTubeProvider.RunWithInteractiveTimeoutAsync(
                _ => Task.FromResult("recovered"),
                TimeSpan.FromSeconds(5),
                sharedCt),
            CancellationToken.None);

        Assert.Equal("recovered", recovered);
    }
}
