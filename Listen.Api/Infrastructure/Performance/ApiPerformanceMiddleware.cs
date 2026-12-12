using System.Diagnostics;

namespace Listen.Api.Infrastructure.Performance;

public sealed class ApiPerformanceMiddleware(RequestDelegate next, ILogger<ApiPerformanceMiddleware> logger)
{
    private static long _activeRequests;

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = context.Request.Headers.TryGetValue("X-Correlation-ID", out var suppliedId)
            && Guid.TryParse(suppliedId.FirstOrDefault(), out var parsedId)
                ? parsedId.ToString("N")
                : Guid.NewGuid().ToString("N");
        context.Response.Headers["X-Correlation-ID"] = correlationId;
        Activity.Current?.SetBaggage("correlation_id", correlationId);
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId });
        var active = Interlocked.Increment(ref _activeRequests);
        var timer = Stopwatch.StartNew();
        try
        {
            await next(context);
        }
        finally
        {
            timer.Stop();
            var remaining = Interlocked.Decrement(ref _activeRequests);
            var route = (context.GetEndpoint() as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText
                ?? "unknown";
            logger.LogInformation("Perf.Api correlation_id={CorrelationId} method={Method} route={Route} status={Status} total_ms={ElapsedMs:F1} active_at_start={ActiveAtStart} active_after={ActiveAfter}",
                correlationId, context.Request.Method, route, context.Response.StatusCode, timer.Elapsed.TotalMilliseconds, active, remaining);
        }
    }
}

public sealed class SerializationMetricsFilter(ILogger<SerializationMetricsFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        return result is IResult httpResult ? new TimedHttpResult(httpResult, logger) : result;
    }

    private sealed class TimedHttpResult(IResult inner, ILogger logger) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var timer = Stopwatch.StartNew();
            await inner.ExecuteAsync(context);
            timer.Stop();
            var route = (context.GetEndpoint() as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText ?? "unknown";
            logger.LogInformation("Perf.Serialization correlation_id={CorrelationId} route={Route} result_write_ms={ElapsedMs:F1} bytes={Bytes}",
                PerformanceCorrelation.CurrentId, route, timer.Elapsed.TotalMilliseconds, context.Response.ContentLength ?? -1);
        }
    }
}
