using System.Diagnostics;
using System.Threading;

namespace Listen.Api.Infrastructure.Performance;

public sealed class ExternalHttpMetricsHandler(ILogger<ExternalHttpMetricsHandler> logger) : DelegatingHandler
{
    private static long _active;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var active = Interlocked.Increment(ref _active);
        var timer = Stopwatch.StartNew();
        var host = request.RequestUri?.Host ?? "unknown";
        var operation = ExternalRequestOperation.Current ?? "unspecified";
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            logger.LogInformation("Perf.External correlation_id={CorrelationId} host={Host} operation={Operation} status={Status} ttfb_ms={ElapsedMs:F1} active={Active}",
                PerformanceCorrelation.CurrentId, host, operation, (int)response.StatusCode, timer.Elapsed.TotalMilliseconds, active);
            return response;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Perf.External correlation_id={CorrelationId} host={Host} operation={Operation} outcome={Outcome} elapsed_ms={ElapsedMs:F1} active={Active}",
                PerformanceCorrelation.CurrentId, host, operation, ex.GetType().Name, timer.Elapsed.TotalMilliseconds, active);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

internal static class ExternalRequestOperation
{
    private static readonly AsyncLocal<string?> CurrentValue = new();

    public static string? Current => CurrentValue.Value;

    public static IDisposable Begin(string operation)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = operation;
        return new OperationScope(() => CurrentValue.Value = previous);
    }

    private sealed class OperationScope(Action restore) : IDisposable
    {
        private Action? _restore = restore;

        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }
}
