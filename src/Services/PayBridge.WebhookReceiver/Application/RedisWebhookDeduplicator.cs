using StackExchange.Redis;

namespace PayBridge.WebhookReceiver.Application;

public interface IWebhookDeduplicator
{
    Task<bool> IsWebhookProcessedAsync(string eventId, CancellationToken ct);
    Task MarkWebhookProcessedAsync(string eventId, CancellationToken ct);
}

/// <summary>
/// Redis fast path for duplicate webhooks. Only written AFTER the database commit, so a crash between
/// the two can never cause a lost update; the processed_webhooks primary key remains the guarantee.
/// </summary>
public sealed class RedisWebhookDeduplicator(IConnectionMultiplexer redis, ILogger<RedisWebhookDeduplicator> logger) : IWebhookDeduplicator
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(72);
    private static string Key(string eventId) => $"paybridge:webhook:{eventId}";

    public async Task<bool> IsWebhookProcessedAsync(string eventId, CancellationToken ct)
    {
        try
        {
            return await redis.GetDatabase().KeyExistsAsync(Key(eventId));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Webhook dedupe cache unavailable; relying on database");
            return false;
        }
    }

    public async Task MarkWebhookProcessedAsync(string eventId, CancellationToken ct)
    {
        try
        {
            await redis.GetDatabase().StringSetAsync(Key(eventId), "1", Ttl);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not cache processed webhook {EventId}", eventId);
        }
    }
}
