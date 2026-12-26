using PayBridge.BuildingBlocks.Health;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Infrastructure;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Persistence;
using PayBridge.SettlementService.Application;
using PayBridge.SettlementService.Consumers;

namespace PayBridge.SettlementService;

public class Program
{
    public const string ServiceName = "settlement-service";

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddPayBridgeObservability(ServiceName,
            tracing => tracing.AddDatabaseInstrumentation().AddCacheInstrumentation(),
            metrics => metrics.AddDatabaseMetrics());

        builder.Services.AddPayBridgeHealthChecks();
        builder.Services.AddPayBridgePersistence(builder.Configuration);
        builder.Services.AddPayBridgeRedis(builder.Configuration);
        builder.Services.AddPayBridgeMessaging(builder.Configuration);
        builder.Services.AddScoped<ISettlementWriter, SettlementWriter>();
        builder.Services.AddHostedService<PaymentCompletedConsumer>();

        var app = builder.Build();
        app.UsePayBridgeRequestLogging();
        app.MapPayBridgeHealthEndpoints();
        app.MapGet("/", () => "PayBridge Settlement Consumer");
        await app.RunAsync();
    }
}
