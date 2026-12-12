using System.Diagnostics;

namespace Listen.Api.Infrastructure.Performance;

public sealed class ApiPerformanceMiddleware(RequestDelegate next, ILogger<ApiPerformanceMiddleware> logger)
{
    private static long _activeRequests;

    public async Task InvokeAsync(HttpContext context)
    {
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
            var route = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.RouteEndpoint>()?.RoutePattern.RawText
                ?? "unknown";
            logger.LogInformation("Perf.Api method={Method} route={Route} status={Status} total_ms={ElapsedMs:F1} active_at_start={ActiveAtStart} active_after={ActiveAfter}",
                context.Request.Method, route, context.Response.StatusCode, timer.Elapsed.TotalMilliseconds, active, remaining);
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
            var route = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.RouteEndpoint>()?.RoutePattern.RawText ?? "unknown";
            logger.LogInformation("Perf.Serialization route={Route} result_write_ms={ElapsedMs:F1} bytes={Bytes}",
                route, timer.Elapsed.TotalMilliseconds, context.Response.ContentLength ?? -1);
        }
    }
}
