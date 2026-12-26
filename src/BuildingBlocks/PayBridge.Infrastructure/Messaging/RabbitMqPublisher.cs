using System.Diagnostics;
using PayBridge.BuildingBlocks.Observability;
using RabbitMQ.Client;

namespace PayBridge.Infrastructure.Messaging;

public sealed record OutgoingMessage(
    string Exchange,
    string RoutingKey,
    Guid MessageId,
    string MessageType,
    ReadOnlyMemory<byte> Body,
    IDictionary<string, object?>? Headers = null);

public interface IMessagePublisher
{
    /// <summary>Publishes with publisher confirms; completes only after the broker acknowledged the message.</summary>
    Task PublishMessageAsync(OutgoingMessage message, CancellationToken ct);
}

public sealed class RabbitMqPublisher(RabbitMqConnectionProvider connections) : IMessagePublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IChannel? _channel;

    public async Task PublishMessageAsync(OutgoingMessage message, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var channel = await GetChannelAsync(ct);
            var properties = new BasicProperties
            {
                MessageId = message.MessageId.ToString(),
                Type = message.MessageType,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
                Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                Headers = message.Headers is null
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?>(message.Headers)
            };
            // Propagate W3C trace context so the consumer span becomes a child of this producer span.
            TraceContext.Inject(Activity.Current, properties.Headers);

            try
            {
                await channel.BasicPublishAsync(message.Exchange, message.RoutingKey, mandatory: false,
                    basicProperties: properties, body: message.Body, cancellationToken: ct);
            }
            catch
            {
                // A failed confirm leaves the channel in an unknown state: recreate on next publish.
                await ResetChannelAsync();
                throw;
            }

            PayBridgeTelemetry.MessagesPublished.Add(1, new TagList { { "routing_key", message.RoutingKey } });
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true }) return _channel;
        await ResetChannelAsync();

        var connection = await connections.GetConnectionAsync(ct);
        _channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            ct);
        await RabbitMqTopology.DeclareExchangesAsync(_channel, ct);
        return _channel;
    }

    private async Task ResetChannelAsync()
    {
        if (_channel is null) return;
        try { await _channel.DisposeAsync(); } catch { /* ignore */ }
        _channel = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ResetChannelAsync();
        _lock.Dispose();
    }
}
