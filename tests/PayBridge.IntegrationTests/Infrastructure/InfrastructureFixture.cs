using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using PayBridge.Domain.Payments;
using PayBridge.Infrastructure.Caching;
using PayBridge.Infrastructure.Messaging;
using PayBridge.Infrastructure.Payments;
using PayBridge.Infrastructure.Persistence;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

namespace PayBridge.IntegrationTests.Infrastructure;

/// <summary>
/// Real PostgreSQL, Redis and RabbitMQ in containers, started once for the whole test collection.
/// The schema is created with the production EF Core migrations.
/// </summary>
public sealed class InfrastructureFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine").WithDatabase("paybridge").WithUsername("paybridge").WithPassword("paybridge").Build();

    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7.4-alpine").Build();

    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder()
        .WithImage("rabbitmq:4.0-management").WithUsername("paybridge").WithPassword("paybridge").Build();

    public IConfiguration Configuration { get; private set; } = default!;

    public Dictionary<string, string?> Settings { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync(), _rabbit.StartAsync());

        Settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:PaymentsDb"] = _postgres.GetConnectionString(),
            ["ConnectionStrings:Redis"] = _redis.GetConnectionString(),
            ["RabbitMq:HostName"] = _rabbit.Hostname,
            ["RabbitMq:Port"] = _rabbit.GetMappedPublicPort(5672).ToString(),
            ["RabbitMq:UserName"] = "paybridge",
            ["RabbitMq:Password"] = "paybridge",
            ["RabbitMq:RetryBaseDelayMs"] = "100",
            ["RabbitMq:RetryMaxDelayMs"] = "500",
            ["RabbitMq:MaxRetryAttempts"] = "2",
            ["Outbox:PollingIntervalMs"] = "100",
            ["OpenTelemetry:OtlpEndpoint"] = "none", // no exporter in tests
            ["Webhook:Secret"] = "whsec_test"
        };
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(Settings).Build();

        // Services under test (WebApplicationFactory) read configuration while building; environment
        // variables are visible at that point and override appsettings.json.
        foreach (var (key, value) in Settings)
            Environment.SetEnvironmentVariable(key.Replace(":", "__"), value);

        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
        await DataSeeder.SeedAsync(db, CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask(), _rabbit.DisposeAsync().AsTask());
    }

    public PayBridgeDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<PayBridgeDbContext>();
        PersistenceExtensions.ConfigureNpgsql(options, _postgres.GetConnectionString());
        return new PayBridgeDbContext(options.Options);
    }

    /// <summary>DI container with the same infrastructure registrations the services use.</summary>
    public ServiceProvider CreateServices(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Configuration);
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment { ApplicationName = "integration-tests", EnvironmentName = "Testing" });
        services.AddPayBridgePersistence(Configuration);
        services.AddPayBridgeRedis(Configuration);
        services.AddPayBridgeMessaging(Configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    /// <summary>Creates a payment through the real lifecycle (row + history + outbox) and returns its id.</summary>
    public async Task<Guid> SeedPaymentAsync(IServiceProvider services, string token = "tok_visa", decimal amount = 42.00m,
        PaymentStatus? status = null, string? providerReference = null)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PayBridgeDbContext>();
        var lifecycle = scope.ServiceProvider.GetRequiredService<IPaymentLifecycle>();

        var payment = Payment.Create("merchant_demo", amount, "USD", $"cust_{Guid.NewGuid():N}"[..20], token,
            $"seed-{Guid.NewGuid():N}", "fingerprint",
            "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", DateTimeOffset.UtcNow);
        lifecycle.InitiatePayment(payment, "tests");
        if (status is PaymentStatus.Processing or PaymentStatus.Completed or PaymentStatus.Failed)
            lifecycle.TransitionPayment(payment, PaymentStatus.Processing, "seed", "tests");
        if (providerReference is not null) payment.AttachProviderReference(providerReference, DateTimeOffset.UtcNow);
        if (status is PaymentStatus.Completed or PaymentStatus.Failed)
            lifecycle.TransitionPayment(payment, status.Value, "seed", "tests");

        await db.SaveChangesAsync();
        return payment.Id;
    }
}

[CollectionDefinition(Name)]
public sealed class IntegrationCollection : ICollectionFixture<InfrastructureFixture>
{
    public const string Name = "integration";
}

public static class Eventually
{
    public static async Task<bool> UntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(150);
        }
        return await condition();
    }
}
