using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Listen.Api.Infrastructure.Performance;

public sealed class DatabaseCommandMetricsInterceptor(ILogger<DatabaseCommandMetricsInterceptor> logger) : DbCommandInterceptor
{
    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
        DbDataReader result, CancellationToken cancellationToken = default)
    {
        Log(command, eventData.Duration);
        return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        Log(command, eventData.Duration);
        return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result,
        CancellationToken cancellationToken = default)
    {
        Log(command, eventData.Duration);
        return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        logger.LogWarning("Perf.Db correlation_id={CorrelationId} operation={Operation} outcome=error duration_ms={DurationMs:F1} error={ErrorType}",
            PerformanceCorrelation.CurrentId, command.CommandType, eventData.Duration.TotalMilliseconds, eventData.Exception.GetType().Name);
        return base.CommandFailedAsync(command, eventData, cancellationToken);
    }

    private void Log(DbCommand command, TimeSpan duration) => logger.LogInformation(
        "Perf.Db correlation_id={CorrelationId} operation={Operation} duration_ms={DurationMs:F1}",
        PerformanceCorrelation.CurrentId, command.CommandType, duration.TotalMilliseconds);
}
