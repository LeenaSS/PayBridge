using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.OpenApi.Models;
using PayBridge.BuildingBlocks.Health;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Infrastructure;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Persistence;
using PayBridge.PaymentApi.Api;
using PayBridge.PaymentApi.Application.Merchants;
using PayBridge.PaymentApi.Application.Payments;
using PayBridge.PaymentApi.Application.Settlements;

namespace PayBridge.PaymentApi;

public class Program
{
    public const string ServiceName = "payment-api";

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
        builder.Services.AddOutboxPublisher(builder.Configuration);

        builder.Services.AddScoped<IPaymentService, PaymentService>();
        builder.Services.AddScoped<IMerchantService, MerchantService>();
        builder.Services.AddScoped<ISettlementQueryService, SettlementQueryService>();

        builder.Services.AddControllers()
            .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "PayBridge Payment Management API",
                Version = "v1",
                Description = "Create and manage payments. Every request is traced end-to-end; see Jaeger at http://localhost:16686."
            });
            var xml = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
            if (File.Exists(xml)) c.IncludeXmlComments(xml);
        });

        var app = builder.Build();

        app.UseExceptionHandler();
        app.UsePayBridgeRequestLogging();
        app.UseSwagger();
        app.UseSwaggerUI(c => c.DocumentTitle = "PayBridge API");
        app.MapControllers();
        app.MapPayBridgeHealthEndpoints();
        app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

        return app;
    }
}
