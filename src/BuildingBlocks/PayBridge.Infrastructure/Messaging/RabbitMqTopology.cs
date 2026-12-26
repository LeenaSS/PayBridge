using RabbitMQ.Client;

namespace PayBridge.Infrastructure.Messaging;

/// <summary>
/// Topology (declared idempotently by every service on start-up):
/// <code>
/// paybridge.events (topic) --routing key--> {queue}
/// {queue}       --reject/nack--> paybridge.dlx (direct) --> {queue}.dlq
/// {queue}.retry --per-message TTL expiry--> default exchange --> {queue}
/// </code>
/// </summary>
public static class RabbitMqTopology
{
    public const string EventsExchange = "paybridge.events";
    public const string DeadLetterExchange = "paybridge.dlx";

    public static string RetryQueue(string queue) => $"{queue}.retry";
    public static string DeadLetterQueue(string queue) => $"{queue}.dlq";

    public static async Task DeclareExchangesAsync(IChannel channel, CancellationToken ct)
    {
        await channel.ExchangeDeclareAsync(EventsExchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
    }

    public static async Task DeclareConsumerQueueAsync(IChannel channel, string queue, IEnumerable<string> routingKeys, CancellationToken ct)
    {
        await DeclareExchangesAsync(channel, ct);

        var dlq = DeadLetterQueue(queue);
        await channel.QueueDeclareAsync(dlq, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await channel.QueueBindAsync(dlq, DeadLetterExchange, queue, cancellationToken: ct);

        await channel.QueueDeclareAsync(RetryQueue(queue), durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = queue
            }, cancellationToken: ct);

        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = DeadLetterExchange,
                ["x-dead-letter-routing-key"] = queue
            }, cancellationToken: ct);

        foreach (var routingKey in routingKeys)
            await channel.QueueBindAsync(queue, EventsExchange, routingKey, cancellationToken: ct);
    }
}
