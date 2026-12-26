using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace PayBridge.Infrastructure;

public static class InfrastructureTelemetry
{
    /// <summary>Database (Npgsql) spans – every SQL command shows up in Jaeger under the calling span.</summary>
    public static TracerProviderBuilder AddDatabaseInstrumentation(this TracerProviderBuilder tracing) =>
        tracing.AddNpgsql();

    /// <summary>Redis command spans; the multiplexer is resolved from DI.</summary>
    public static TracerProviderBuilder AddCacheInstrumentation(this TracerProviderBuilder tracing) =>
        tracing.AddRedisInstrumentation(o => o.SetVerboseDatabaseStatements = false);

    public static MeterProviderBuilder AddDatabaseMetrics(this MeterProviderBuilder metrics) =>
        metrics.AddMeter("Npgsql");
}
