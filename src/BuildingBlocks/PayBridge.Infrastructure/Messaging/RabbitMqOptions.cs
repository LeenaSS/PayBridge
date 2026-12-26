namespace PayBridge.Infrastructure.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";

    /// <summary>How many times a consumer retries a message (via the delayed retry queue) before dead-lettering it.</summary>
    public int MaxRetryAttempts { get; set; } = 5;

    /// <summary>Base delay for exponential retry backoff: delay = base * 2^(attempt-1), capped.</summary>
    public int RetryBaseDelayMs { get; set; } = 1000;
    public int RetryMaxDelayMs { get; set; } = 60_000;

    public ushort PrefetchCount { get; set; } = 10;
}

public static class RetryBackoff
{
    /// <summary>Exponential backoff for broker-level redelivery: 1s, 2s, 4s, 8s... capped at <paramref name="maxDelay"/>.</summary>
    public static TimeSpan Compute(int attempt, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        if (attempt < 1) attempt = 1;
        var factor = Math.Pow(2, Math.Min(attempt - 1, 30));
        var ms = Math.Min(baseDelay.TotalMilliseconds * factor, maxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(ms);
    }

    public static bool ShouldDeadLetter(int retriesSoFar, int maxRetries) => retriesSoFar >= maxRetries;
}
