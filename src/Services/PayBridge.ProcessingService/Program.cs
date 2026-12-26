using OpenTelemetry.Trace;
using Polly;
using PayBridge.BuildingBlocks.Health;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Fraud.Grpc;
using PayBridge.Infrastructure;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Persistence;
using PayBridge.ProcessingService.Application;
using PayBridge.ProcessingService.Clients;
using PayBridge.ProcessingService.Consumers;
using PayBridge.ProcessingService.Resilience;

namespace PayBridge.ProcessingService;

public sealed class ProcessingOptions
{
    public const string SectionName = "Processing";
    public string FraudServiceUrl { get; set; } = "http://localhost:5002";
    public string ProviderBaseUrl { get; set; } = "http://localhost:5004/";
    public ResilienceSettings Fraud { get; set; } = new() { AttemptTimeoutMs = 2_000, TotalTimeoutMs = 10_000 };
    public ResilienceSettings Provider { get; set; } = new();
}

public class Program
{
    public const string ServiceName = "processing-service";

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var options = builder.Configuration.GetSection(ProcessingOptions.SectionName).Get<ProcessingOptions>() ?? new ProcessingOptions();

        builder.AddPayBridgeObservability(ServiceName,
            tracing => tracing
                .AddDatabaseInstrumentation()
                .AddCacheInstrumentation()
                .AddGrpcClientInstrumentation(),
            metrics => metrics.AddDatabaseMetrics());

        builder.Services.AddPayBridgeHealthChecks();
        builder.Services.AddPayBridgePersistence(builder.Configuration);
        builder.Services.AddPayBridgeRedis(builder.Configuration);
        builder.Services.AddPayBridgeMessaging(builder.Configuration);
        builder.Services.AddOutboxPublisher(builder.Configuration);

        // gRPC client -> Fraud Detection Service.
        builder.Services
            .AddGrpcClient<FraudCheck.FraudCheckClient>(o => o.Address = new Uri(options.FraudServiceUrl))
            .ConfigureChannel(c => c.ThrowOperationCanceledOnCancellation = true);
        builder.Services.AddResiliencePipeline(ResiliencePolicies.FraudPipeline, (pipeline, ctx) =>
            ResiliencePolicies.ConfigureFraud(pipeline, options.Fraud,
                ctx.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Resilience.FraudService")));
        builder.Services.AddSingleton(options.Fraud);
        builder.Services.AddScoped<IFraudCheckService, GrpcFraudCheckService>();

        // HTTP client -> external payment provider.
        builder.Services
            .AddHttpClient<IPaymentProviderClient, HttpPaymentProviderClient>(c =>
            {
                c.BaseAddress = new Uri(options.ProviderBaseUrl);
                c.Timeout = TimeSpan.FromMilliseconds(options.Provider.TotalTimeoutMs + 5_000);
            })
            .AddResilienceHandler(ResiliencePolicies.ProviderPipeline, (pipeline, ctx) =>
                ResiliencePolicies.ConfigureProvider(pipeline, options.Provider,
                    ctx.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Resilience.PaymentProvider")));

        builder.Services.AddScoped<IPaymentProcessor, PaymentProcessor>();
        builder.Services.AddHostedService<PaymentInitiatedConsumer>();

        var app = builder.Build();
        app.UsePayBridgeRequestLogging();
        app.MapPayBridgeHealthEndpoints();
        app.MapGet("/", () => "PayBridge Payment Processing Service");

        await app.RunAsync();
    }
}
