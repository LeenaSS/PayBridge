using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PayBridge.BuildingBlocks.Health;
using PayBridge.Infrastructure.Outbox;
using PayBridge.Infrastructure.Payments;

namespace PayBridge.Infrastructure.Persistence;

public static class PersistenceExtensions
{
    public const string ConnectionStringName = "PaymentsDb";

    public static IServiceCollection AddPayBridgePersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName)
                               ?? throw new InvalidOperationException($"Connection string '{ConnectionStringName}' is missing.");

        services.AddDbContext<PayBridgeDbContext>(o => ConfigureNpgsql(o, connectionString));
        services.AddScoped<IOutboxWriter, OutboxWriter>();
        services.AddScoped<IPaymentLifecycle, PaymentLifecycle>();
        services.AddSingleton(TimeProvider.System);

        services.AddHealthChecks()
            .AddDbContextCheck<PayBridgeDbContext>("postgresql", tags: [HealthTags.Ready]);
        return services;
    }

    public static void ConfigureNpgsql(DbContextOptionsBuilder options, string connectionString) =>
        options
            // No EnableRetryOnFailure: we use explicit transactions (outbox, webhook inbox) and rely on
            // message/HTTP level retries instead of an execution strategy.
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention();

    /// <summary>True when the exception is a PostgreSQL unique-constraint violation (SQLSTATE 23505).</summary>
    public static bool IsUniqueViolation(this Exception exception, string? constraintName = null)
    {
        var pg = exception as PostgresException ?? exception.InnerException as PostgresException;
        return pg is { SqlState: PostgresErrorCodes.UniqueViolation }
               && (constraintName is null || pg.ConstraintName == constraintName);
    }
}
