using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Serilog.Sinks.OpenTelemetry;

namespace PayBridge.BuildingBlocks.Observability;

public static class ObservabilityExtensions
{
    /// <summary>
    /// Wires Serilog structured logging and OpenTelemetry tracing + metrics. Traces, metrics and logs go to the Collector over OTLP.
    /// Callers add transport specific instrumentation (Npgsql, Redis, gRPC) through the callbacks.
    /// </summary>
    public static IHostApplicationBuilder AddPayBridgeObservability(
        this IHostApplicationBuilder builder,
        string serviceName,
        Action<TracerProviderBuilder>? configureTracing = null,
        Action<MeterProviderBuilder>? configureMetrics = null)
    {
        var otlpEndpoint = builder.Configuration["OpenTelemetry:OtlpEndpoint"];
        if (string.Equals(otlpEndpoint, "none", StringComparison.OrdinalIgnoreCase)) otlpEndpoint = null;

        builder.Services.AddSerilog((services, cfg) =>
        {
            cfg.MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
                .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
                .MinimumLevel.Override("Polly", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Service", serviceName)
                .Enrich.With<ActivityEnricher>()
                .Enrich.With<SensitiveDataMaskingEnricher>()
                .ReadFrom.Configuration(builder.Configuration)
                .WriteTo.Console(new RenderedCompactJsonFormatter());

            // Same enriched (and PII-masked) events as the console, sent to the Collector in background batches.
            if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                cfg.WriteTo.OpenTelemetry(o =>
                {
                    o.Endpoint = otlpEndpoint;
                    o.Protocol = OtlpProtocol.Grpc;
                    o.ResourceAttributes = new Dictionary<string, object>
                    {
                        ["service.name"] = serviceName,
                        ["service.namespace"] = "paybridge",
                        ["service.version"] = "1.0.0",
                        ["service.instance.id"] = Environment.MachineName,
                        ["deployment.environment"] = builder.Environment.EnvironmentName
                    };
                    // Do not create spans for the log export calls themselves.
                    o.OnBeginSuppressInstrumentation = SuppressInstrumentationScope.Begin;
                });
        });

        var samplingRatio = builder.Configuration.GetValue("OpenTelemetry:SamplingRatio", 1.0);
        var exportIntervalMs = builder.Configuration.GetValue("OpenTelemetry:MetricExportIntervalMs", 10_000);

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r
                .AddService(serviceName, serviceNamespace: "paybridge", serviceVersion: "1.0.0",
                    serviceInstanceId: Environment.MachineName)
                .AddAttributes([new("deployment.environment", builder.Environment.EnvironmentName)]))
            .WithTracing(tracing =>
            {
                tracing
                    .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(samplingRatio)))
                    .AddSource(PayBridgeTelemetry.SourceName)
                    .AddAspNetCoreInstrumentation(o =>
                    {
                        o.RecordException = true;
                        o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health")
                                          && !ctx.Request.Path.StartsWithSegments("/swagger");
                    })
                    .AddHttpClientInstrumentation(o => o.RecordException = true);
                configureTracing?.Invoke(tracing);
                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                    tracing.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(PayBridgeTelemetry.MeterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();
                configureMetrics?.Invoke(metrics);
                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                    metrics.AddOtlpExporter((exporter, reader) =>
                    {
                        exporter.Endpoint = new Uri(otlpEndpoint);
                        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = exportIntervalMs;
                    });
            });

        return builder;
    }

    /// <summary>HTTP request logging with payment-friendly properties (no bodies, no headers).</summary>
    public static WebApplication UsePayBridgeRequestLogging(this WebApplication app)
    {
        app.UseSerilogRequestLogging(o =>
        {
            o.GetLevel = (ctx, _, ex) =>
                ex is not null || ctx.Response.StatusCode >= 500 ? LogEventLevel.Error
                : ctx.Request.Path.StartsWithSegments("/health") ? LogEventLevel.Verbose
                : LogEventLevel.Information;
        });
        return app;
    }
}
