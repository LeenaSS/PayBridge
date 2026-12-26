using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PayBridge.BuildingBlocks.Observability;
using PayBridge.Domain.Merchants;
using PayBridge.Infrastructure.Persistence;
using StackExchange.Redis;

namespace PayBridge.Infrastructure.Caching;

public interface IMerchantConfigurationProvider
{
    Task<MerchantConfiguration?> GetMerchantConfigurationAsync(string merchantId, CancellationToken ct);
    Task InvalidateMerchantConfigurationAsync(string merchantId, CancellationToken ct);
}

/// <summary>Cache-aside over Redis for merchant configuration (read on every payment, changed rarely).</summary>
public sealed class CachedMerchantConfigurationProvider(
    PayBridgeDbContext db,
    IConnectionMultiplexer redis,
    ILogger<CachedMerchantConfigurationProvider> logger) : IMerchantConfigurationProvider
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly System.Diagnostics.Metrics.Counter<long> CacheLookups =
        PayBridgeTelemetry.Meter.CreateCounter<long>("paybridge.cache.lookups", "{lookup}", "Cache lookups by cache and result.");

    private static string Key(string merchantId) => $"paybridge:merchant:{merchantId}";

    public async Task<MerchantConfiguration?> GetMerchantConfigurationAsync(string merchantId, CancellationToken ct)
    {
        try
        {
            var cached = await redis.GetDatabase().StringGetAsync(Key(merchantId));
            if (!cached.IsNullOrEmpty)
            {
                CacheLookups.Add(1, new TagList { { "cache", "merchant" }, { "result", "hit" } });
                return JsonSerializer.Deserialize<MerchantConfiguration>(cached.ToString());
            }
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or JsonException)
        {
            logger.LogWarning(ex, "Merchant cache read failed for {MerchantId}; using database", merchantId);
        }

        CacheLookups.Add(1, new TagList { { "cache", "merchant" }, { "result", "miss" } });
        var merchant = await db.MerchantConfigurations.AsNoTracking().FirstOrDefaultAsync(m => m.MerchantId == merchantId, ct);
        if (merchant is null) return null;

        try
        {
            await redis.GetDatabase().StringSetAsync(Key(merchantId), JsonSerializer.Serialize(merchant), Ttl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Merchant cache write failed for {MerchantId}", merchantId);
        }

        return merchant;
    }

    public async Task InvalidateMerchantConfigurationAsync(string merchantId, CancellationToken ct)
    {
        try
        {
            await redis.GetDatabase().KeyDeleteAsync(Key(merchantId));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Merchant cache invalidation failed for {MerchantId}", merchantId);
        }
    }
}
