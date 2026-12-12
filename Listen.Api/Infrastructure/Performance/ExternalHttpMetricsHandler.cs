using System.Diagnostics;

namespace Listen.Api.Infrastructure.Performance;

public sealed class ExternalHttpMetricsHandler(ILogger<ExternalHttpMetricsHandler> logger) : DelegatingHandler
{
    private static long _active;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var active = Interlocked.Increment(ref _active);
        var timer = Stopwatch.StartNew();
        var host = request.RequestUri?.Host ?? "unknown";
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            logger.LogInformation("Perf.External correlation_id={CorrelationId} host={Host} status={Status} ttfb_ms={ElapsedMs:F1} active={Active}",
                PerformanceCorrelation.CurrentId, host, (int)response.StatusCode, timer.Elapsed.TotalMilliseconds, active);
            return response;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Perf.External correlation_id={CorrelationId} host={Host} outcome={Outcome} elapsed_ms={ElapsedMs:F1} active={Active}",
                PerformanceCorrelation.CurrentId, host, ex.GetType().Name, timer.Elapsed.TotalMilliseconds, active);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}
