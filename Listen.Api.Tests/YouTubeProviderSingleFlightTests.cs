using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class YouTubeProviderSingleFlightTests
{
    [Fact]
    public async Task ConcurrentCallersWithSameKeyShareSingleExecution()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;

        var task1 = provider.RunSingleFlightAsync("key:shared", async ct =>
        {
            Interlocked.Increment(ref executions);
            started.SetResult();
            return await release.Task.WaitAsync(ct);
        }, CancellationToken.None);

        await started.Task;

        var task2 = provider.RunSingleFlightAsync("key:shared", async ct =>
        {
            Interlocked.Increment(ref executions);
            return await release.Task.WaitAsync(ct);
        }, CancellationToken.None);

        release.SetResult("ok");

        var results = await Task.WhenAll(task1, task2);
        Assert.Equal(1, executions);
        Assert.Equal(["ok", "ok"], results);
    }

    [Fact]
    public async Task FirstCallerCancels_SecondCallerStillReceivesResult()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedCancelled = false;

        using var cts1 = new CancellationTokenSource();
        var task1 = provider.RunSingleFlightAsync("key:cancel-first", async ct =>
        {
            started.SetResult();
            using var reg = ct.Register(() => sharedCancelled = true);
            return await release.Task.WaitAsync(ct);
        }, cts1.Token);

        await started.Task;

        var task2 = provider.RunSingleFlightAsync("key:cancel-first", _ =>
            Task.FromResult("should-not-run"), CancellationToken.None);

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);
        Assert.False(sharedCancelled);

        release.SetResult("winner");
        Assert.Equal("winner", await task2);
    }

    [Fact]
    public async Task SecondCallerCancels_FirstCallerStillReceivesResult()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts2 = new CancellationTokenSource();
        var task1 = provider.RunSingleFlightAsync("key:cancel-second", async ct =>
        {
            started.SetResult();
            return await release.Task.WaitAsync(ct);
        }, CancellationToken.None);

        await started.Task;

        var task2 = provider.RunSingleFlightAsync("key:cancel-second", _ =>
            Task.FromResult("should-not-run"), cts2.Token);

        cts2.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task2);

        release.SetResult("first-wins");
        Assert.Equal("first-wins", await task1);
    }

    [Fact]
    public async Task AllCallersCancel_CancelsSharedOperation()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var task1 = provider.RunSingleFlightAsync("key:cancel-all", async ct =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return "never";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                sharedCancelled.TrySetResult();
                throw;
            }
        }, cts1.Token);

        await started.Task;

        var task2 = provider.RunSingleFlightAsync("key:cancel-all", _ =>
            Task.FromResult("should-not-run"), cts2.Token);

        cts1.Cancel();
        cts2.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task2);
        await sharedCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SharedExceptionPropagatesAndAllowsSubsequentRetry()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var task1 = provider.RunSingleFlightAsync("key:fail", async ct =>
        {
            started.SetResult();
            return await fail.Task.WaitAsync(ct);
        }, CancellationToken.None);

        await started.Task;

        var task2 = provider.RunSingleFlightAsync("key:fail", _ =>
            Task.FromResult("should-not-run"), CancellationToken.None);

        fail.SetException(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => task1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => task2);

        var recovered = await provider.RunSingleFlightAsync("key:fail", _ =>
            Task.FromResult("recovered"), CancellationToken.None);
        Assert.Equal("recovered", recovered);
    }

    [Fact]
    public async Task DifferentKeysExecuteIndependently()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);
        var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var taskA = provider.RunSingleFlightAsync("key:a", async ct =>
        {
            startedA.SetResult();
            return await releaseA.Task.WaitAsync(ct);
        }, CancellationToken.None);

        var taskB = provider.RunSingleFlightAsync("key:b", async ct =>
        {
            startedB.SetResult();
            return await releaseB.Task.WaitAsync(ct);
        }, CancellationToken.None);

        await Task.WhenAll(startedA.Task, startedB.Task);

        releaseB.SetResult("B");
        Assert.Equal("B", await taskB);

        releaseA.SetResult("A");
        Assert.Equal("A", await taskA);
    }

    [Fact]
    public void EntryRejectsNewWaiterOnceLastWaiterReleasesAndDisposesAfterCompletion()
    {
        var registry = new System.Collections.Concurrent.ConcurrentDictionary<string, YouTubeProvider.SingleFlightEntry>(StringComparer.Ordinal);
        using var entry = new YouTubeProvider.SingleFlightEntry(null);
        registry["k"] = entry;

        Assert.True(entry.TryEnterWaiter(out var afterFirst));
        Assert.Equal(1, afterFirst);

        // Último waiter sai antes da conclusão -> marca cancelamento e remove da registry.
        entry.ReleaseWaiter("k", registry);
        Assert.False(registry.ContainsKey("k"));
        Assert.True(entry.GetToken().IsCancellationRequested);

        // Novo consumidor tentando entrar na entrada encerrada é recusado.
        Assert.False(entry.TryEnterWaiter(out _));
        Assert.False(entry.IsDisposed);

        // Após a conclusão da operação compartilhada, o CTS é descartado.
        entry.MarkTaskCompleted();
        Assert.True(entry.IsDisposed);
    }

    [Fact]
    public void EntryDisposesCtsOnlyAfterBothTaskCompletionAndLastWaiterRelease()
    {
        var registry = new System.Collections.Concurrent.ConcurrentDictionary<string, YouTubeProvider.SingleFlightEntry>(StringComparer.Ordinal);
        using var entry = new YouTubeProvider.SingleFlightEntry(null);
        registry["k"] = entry;

        Assert.True(entry.TryEnterWaiter(out _));
        Assert.True(entry.TryEnterWaiter(out _));

        // Task termina antes dos waiters saírem -> CTS ainda não descartado.
        entry.MarkTaskCompleted();
        Assert.False(entry.IsDisposed);

        // Novo waiter também não entra em entrada já concluída.
        Assert.False(entry.TryEnterWaiter(out _));

        // Primeiro waiter sai -> ainda há 1 waiter ativo.
        entry.ReleaseWaiter("k", registry);
        Assert.False(entry.IsDisposed);

        // Último waiter sai -> CTS é descartado imediatamente.
        entry.ReleaseWaiter("k", registry);
        Assert.True(entry.IsDisposed);
    }

    [Fact]
    public async Task BurstCancellationOfManyWaitersLeavesRegistryCleanAndAllowsFreshCall()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int waiterCount = 12;
        var tokens = Enumerable.Range(0, waiterCount).Select(_ => new CancellationTokenSource()).ToArray();

        try
        {
            var tasks = new List<Task<string>>(waiterCount);
            tasks.Add(provider.RunSingleFlightAsync("key:burst", async ct =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return "never";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    sharedCancelled.TrySetResult();
                    throw;
                }
            }, tokens[0].Token));

            await started.Task;

            for (var i = 1; i < waiterCount; i++)
            {
                tasks.Add(provider.RunSingleFlightAsync("key:burst", _ =>
                    Task.FromResult("should-not-run"), tokens[i].Token));
            }

            foreach (var cts in tokens)
                cts.Cancel();

            foreach (var t in tasks)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);

            await sharedCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var fresh = await provider.RunSingleFlightAsync("key:burst", _ =>
                Task.FromResult("fresh-ok"), CancellationToken.None);
            Assert.Equal("fresh-ok", fresh);
        }
        finally
        {
            foreach (var cts in tokens)
                cts.Dispose();
        }
    }

    [Fact]
    public async Task OperationTimeoutCancelsSharedOperationAndAllowsRetry()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.RunSingleFlightAsync("key:timeout", async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return "never";
            }, CancellationToken.None, operationTimeout: TimeSpan.FromMilliseconds(30)));

        var recovered = await provider.RunSingleFlightAsync("key:timeout", _ =>
            Task.FromResult("after-timeout"), CancellationToken.None);
        Assert.Equal("after-timeout", recovered);
    }
}
