using System.Diagnostics;

namespace Listen.Api.Infrastructure.Performance;

public static class PerformanceCorrelation
{
    public static string? CurrentId => Activity.Current?.GetBaggageItem("correlation_id");
}
