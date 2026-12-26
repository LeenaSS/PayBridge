using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Configuration;
using PayBridge.Infrastructure.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace PayBridge.IntegrationTests.Infrastructure;

public sealed record ReceivedMessage(string RoutingKey, string Body, IDictionary<string, object?> Headers)
{
    public string? Header(string key) =>
        Headers.TryGetValue(key, out var v) ? v is byte[] b ? Encoding.UTF8.GetString(b) : v?.ToString() : null;
}

/// <summary>Test-side RabbitMQ helper: listens on a temporary queue, publishes raw messages, inspects queues.</summary>
public sealed class RabbitMqProbe : IAsyncDisposable
{
    private readonly IConnection _connection;
    private readonly IChannel _channel;
    public ConcurrentQueue<ReceivedMessage> Messages { get; } = new();

    private RabbitMqProbe(IConnection connection, IChannel channel)
    {
        _connection = connection;
        _channel = channel;
    }

    public static async Task<RabbitMqProbe> CreateAsync(IConfiguration configuration)
    {
        var factory = new ConnectionFactory
        {
            HostName = configuration["RabbitMq:HostName"]!,
            Port = int.Parse(configuration["RabbitMq:Port"]!),
            UserName = configuration["RabbitMq:UserName"]!,
            Password = configuration["RabbitMq:Password"]!
        };
        var connection = await factory.CreateConnectionAsync();
        var channel = await connection.CreateChannelAsync();
        await RabbitMqTopology.DeclareExchangesAsync(channel, CancellationToken.None);
        return new RabbitMqProbe(connection, channel);
    }

    public async Task SubscribeAsync(string routingKey)
    {
        var queue = (await _channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true)).QueueName;
        await _channel.QueueBindAsync(queue, RabbitMqTopology.EventsExchange, routingKey);
        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += (_, ea) =>
        {
            Messages.Enqueue(new ReceivedMessage(ea.RoutingKey, Encoding.UTF8.GetString(ea.Body.Span),
                ea.BasicProperties.Headers ?? new Dictionary<string, object?>()));
            return Task.CompletedTask;
        };
        await _channel.BasicConsumeAsync(queue, autoAck: true, consumer);
    }

    public async Task PublishRawAsync(string routingKey, string body)
    {
        var props = new BasicProperties { MessageId = Guid.NewGuid().ToString(), ContentType = "application/json", Headers = new Dictionary<string, object?>() };
        await _channel.BasicPublishAsync(RabbitMqTopology.EventsExchange, routingKey, false, props, Encoding.UTF8.GetBytes(body));
    }

    public async Task<uint> MessageCountAsync(string queue) => await _channel.MessageCountAsync(queue);

    public async Task PurgeAsync(string queue) => await _channel.QueuePurgeAsync(queue);

    public async ValueTask DisposeAsync()
    {
        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
