using Microsoft.OpenApi.Models;
using PayBridge.BuildingBlocks.Health;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.ProviderService.Simulation;
using PayBridge.ProviderService.Webhooks;

namespace PayBridge.ProviderService;

/// <summary>Mock external payment service provider (PSP) reachable over HTTP.</summary>
public class Program
{
    public const string ServiceName = "payment-provider";

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddPayBridgeObservability(ServiceName);
        builder.Services.AddPayBridgeHealthChecks();
        builder.Services.Configure<ProviderOptions>(builder.Configuration.GetSection(ProviderOptions.SectionName));
        builder.Services.AddSingleton<ChargeStore>();
        builder.Services.AddSingleton<WebhookQueue>();
        builder.Services.AddHostedService<WebhookDispatcher>();
        builder.Services.AddHttpClient("webhooks", c => c.Timeout = TimeSpan.FromSeconds(10));

        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c => c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "Mock Payment Provider",
            Version = "v1",
            Description = "Simulated PSP. Behaviour is driven by test tokens: tok_visa (success), tok_decline (402), " +
                          "tok_insufficient_funds (failure webhook), tok_flaky (503 twice then OK), tok_error (always 503), " +
                          "tok_timeout (slow), tok_duplicate_webhook (webhook delivered twice)."
        }));

        var app = builder.Build();
        app.UsePayBridgeRequestLogging();
        app.UseSwagger();
        app.UseSwaggerUI();
        app.MapControllers();
        app.MapPayBridgeHealthEndpoints();
        app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

        await app.RunAsync();
    }
}
