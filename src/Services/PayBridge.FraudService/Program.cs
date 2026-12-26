using PayBridge.BuildingBlocks.Health;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.FraudService.Rules;
using PayBridge.FraudService.Services;

namespace PayBridge.FraudService;

/// <summary>
/// Mock fraud engine exposed over gRPC. Port 8080 = HTTP/2 (gRPC, h2c); port 8081 = HTTP/1.1 (health probes).
/// </summary>
public class Program
{
    public const string ServiceName = "fraud-service";

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddPayBridgeObservability(ServiceName);
        builder.Services.AddPayBridgeHealthChecks();
        builder.Services.Configure<FraudOptions>(builder.Configuration.GetSection(FraudOptions.SectionName));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<FraudRulesEngine>();
        builder.Services.AddGrpc(o => o.EnableDetailedErrors = builder.Environment.IsDevelopment());

        var app = builder.Build();
        app.UsePayBridgeRequestLogging();
        app.MapGrpcService<FraudCheckGrpcService>();
        app.MapPayBridgeHealthEndpoints();
        app.MapGet("/", () => "PayBridge Fraud Detection gRPC service (paybridge.fraud.v1.FraudCheck)");

        await app.RunAsync();
    }
}
