using System.Text.Json;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace PayBridge.Infrastructure.Caching;

public enum IdempotencyState
{
    InProgress,
    Completed
}

public sealed record IdempotencyRecord(IdempotencyState State, string Fingerprint, Guid? ResourceId);

/// <summary>
/// Fast-path idempotency store. The database unique index (merchant_id, idempotency_key) remains the
/// source of truth; Redis gives cheap replays and a short lock against concurrent duplicates.
/// All methods degrade (return "unknown") when Redis is unavailable instead of failing the request.
/// </summary>
public interface IIdempotencyStore
{
    Task<IdempotencyRecord?> GetIdempotencyRecordAsync(string scope, string key, CancellationToken ct);
    Task<bool> TryBeginRequestAsync(string scope, string key, string fingerprint, TimeSpan lockTtl, CancellationToken ct);
    Task CompleteRequestAsync(string scope, string key, string fingerprint, Guid resourceId, TimeSpan ttl, CancellationToken ct);
    Task ReleaseRequestAsync(string scope, string key, CancellationToken ct);
}

public sealed class RedisIdempotencyStore(IConnectionMultiplexer redis, ILogger<RedisIdempotencyStore> logger) : IIdempotencyStore
{
    private static string RedisKey(string scope, string key) => $"paybridge:idempotency:{scope}:{key}";

    public async Task<IdempotencyRecord?> GetIdempotencyRecordAsync(string scope, string key, CancellationToken ct)
    {
        try
        {
            var value = await redis.GetDatabase().StringGetAsync(RedisKey(scope, key));
            return value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<IdempotencyRecord>(value.ToString());
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or JsonException)
        {
            logger.LogWarning(ex, "Idempotency lookup failed; falling back to database");
            return null;
        }
    }

    public async Task<bool> TryBeginRequestAsync(string scope, string key, string fingerprint, TimeSpan lockTtl, CancellationToken ct)
    {
        try
        {
            var record = JsonSerializer.Serialize(new IdempotencyRecord(IdempotencyState.InProgress, fingerprint, null));
            return await redis.GetDatabase().StringSetAsync(RedisKey(scope, key), record, lockTtl, When.NotExists);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Idempotency lock unavailable; relying on database unique constraint");
            return true;
        }
    }

    public async Task CompleteRequestAsync(string scope, string key, string fingerprint, Guid resourceId, TimeSpan ttl, CancellationToken ct)
    {
        try
        {
            var record = JsonSerializer.Serialize(new IdempotencyRecord(IdempotencyState.Completed, fingerprint, resourceId));
            await redis.GetDatabase().StringSetAsync(RedisKey(scope, key), record, ttl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not cache idempotency result");
        }
    }

    public async Task ReleaseRequestAsync(string scope, string key, CancellationToken ct)
    {
        try
        {
            await redis.GetDatabase().KeyDeleteAsync(RedisKey(scope, key));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not release idempotency lock");
        }
    }
}
