using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using PayBridge.BuildingBlocks.Health;
using PayBridge.Infrastructure.Features;
using StackExchange.Redis;

namespace PayBridge.Infrastructure.Caching;

public static class RedisExtensions
{
    public static IServiceCollection AddPayBridgeRedis(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Redis") ?? "localhost:6379";
        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var options = ConfigurationOptions.Parse(connectionString);
            options.AbortOnConnectFail = false; // start even if Redis is down; we degrade gracefully
            options.ConnectTimeout = 3000;
            options.SyncTimeout = 2000;
            options.AsyncTimeout = 2000;
            return ConnectionMultiplexer.Connect(options);
        });

        services.AddSingleton<IIdempotencyStore, RedisIdempotencyStore>();
        services.AddScoped<IMerchantConfigurationProvider, CachedMerchantConfigurationProvider>();
        services.Configure<FeatureOptions>(configuration.GetSection(FeatureOptions.SectionName));
        services.AddSingleton<IFeatureFlagService, RedisFeatureFlagService>();

        services.AddHealthChecks().AddCheck<RedisHealthCheck>("redis", tags: [HealthTags.Ready]);
        return services;
    }
}

public sealed class RedisHealthCheck(IConnectionMultiplexer redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            var latency = await redis.GetDatabase().PingAsync();
            return HealthCheckResult.Healthy($"Redis ping {latency.TotalMilliseconds:F1} ms");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Redis unreachable", ex);
        }
    }
}
