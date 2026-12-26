using Microsoft.OpenApi.Models;
using PayBridge.BuildingBlocks.Health;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Infrastructure;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Persistence;
using PayBridge.WebhookReceiver.Api;
using PayBridge.WebhookReceiver.Application;

namespace PayBridge.WebhookReceiver;

public class Program
{
    public const string ServiceName = "webhook-receiver";

    public static async Task Main(string[] args) => await CreateApp(args).RunAsync();

    public static WebApplication CreateApp(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddPayBridgeObservability(ServiceName,
            tracing => tracing.AddDatabaseInstrumentation().AddCacheInstrumentation(),
            metrics => metrics.AddDatabaseMetrics());

        builder.Services.AddPayBridgeHealthChecks();
        builder.Services.AddPayBridgePersistence(builder.Configuration);
        builder.Services.AddPayBridgeRedis(builder.Configuration);
        builder.Services.AddPayBridgeMessaging(builder.Configuration);
        builder.Services.AddOutboxPublisher(builder.Configuration); // publishes PaymentCompleted / PaymentFailed

        builder.Services.Configure<WebhookOptions>(builder.Configuration.GetSection(WebhookOptions.SectionName));
        builder.Services.AddSingleton<IWebhookDeduplicator, RedisWebhookDeduplicator>();
        builder.Services.AddScoped<IWebhookProcessor, WebhookProcessor>();

        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c => c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "PayBridge Webhook Receiver",
            Version = "v1",
            Description = "Receives signed payment status callbacks from the provider (deduplicated by eventId)."
        }));

        var app = builder.Build();
        app.UsePayBridgeRequestLogging();
        // Buffer request bodies so the HMAC can be verified over the exact bytes received.
        app.Use((ctx, next) =>
        {
            ctx.Request.EnableBuffering();
            return next(ctx);
        });
        app.UseSwagger();
        app.UseSwaggerUI();
        app.MapControllers();
        app.MapPayBridgeHealthEndpoints();
        app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
        return app;
    }
}
