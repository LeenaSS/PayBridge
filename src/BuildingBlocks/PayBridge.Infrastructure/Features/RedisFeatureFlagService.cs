using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace PayBridge.Infrastructure.Features;

public sealed class FeatureOptions
{
    public const string SectionName = "Features";

    /// <summary>Default when no runtime override exists in Redis (appsettings, reloadable).</summary>
    public bool PaymentProcessingEnabled { get; set; } = true;
}

public interface IFeatureFlagService
{
    Task<bool> IsPaymentProcessingEnabledAsync(CancellationToken ct);
    Task SetPaymentProcessingEnabledAsync(bool enabled, CancellationToken ct);
}

/// <summary>
/// Runtime kill-switch shared by all instances through Redis. Falls back to configuration
/// (IOptionsMonitor, so appsettings changes are also picked up without a restart).
/// </summary>
public sealed class RedisFeatureFlagService(
    IConnectionMultiplexer redis,
    IOptionsMonitor<FeatureOptions> options,
    ILogger<RedisFeatureFlagService> logger) : IFeatureFlagService
{
    public const string ProcessingKey = "paybridge:features:payment-processing-enabled";

    public async Task<bool> IsPaymentProcessingEnabledAsync(CancellationToken ct)
    {
        try
        {
            var value = await redis.GetDatabase().StringGetAsync(ProcessingKey);
            if (!value.IsNullOrEmpty && bool.TryParse(value.ToString(), out var enabled)) return enabled;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Feature flag lookup failed; using configured default");
        }

        return options.CurrentValue.PaymentProcessingEnabled;
    }

    public async Task SetPaymentProcessingEnabledAsync(bool enabled, CancellationToken ct)
    {
        await redis.GetDatabase().StringSetAsync(ProcessingKey, enabled.ToString());
        logger.LogWarning("Payment processing feature flag set to {Enabled}", enabled);
    }
}
