using Microsoft.EntityFrameworkCore;
using PayBridge.Infrastructure.Persistence;

namespace PayBridge.Migrator;

/// <summary>
/// One-shot container: applies EF Core migrations and seeds reference data, then exits 0.
/// Every other service waits for it (depends_on: service_completed_successfully), so no two
/// services ever race to migrate the schema.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        var connectionString = builder.Configuration.GetConnectionString(PersistenceExtensions.ConnectionStringName)
                               ?? throw new InvalidOperationException("ConnectionStrings:PaymentsDb is missing");
        builder.Services.AddDbContext<PayBridgeDbContext>(o => PersistenceExtensions.ConfigureNpgsql(o, connectionString));

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Migrator");

        for (var attempt = 1; attempt <= 30; attempt++)
        {
            try
            {
                await using var scope = host.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<PayBridgeDbContext>();
                var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
                logger.LogInformation("Applying {Count} pending migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
                await db.Database.MigrateAsync();
                await DataSeeder.SeedAsync(db, CancellationToken.None);
                logger.LogInformation("Database is up to date and seeded");
                return 0;
            }
            catch (Exception ex) when (attempt < 30)
            {
                logger.LogWarning("Database not ready (attempt {Attempt}/30): {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Migration failed");
                return 1;
            }
        }
        return 1;
    }
}
