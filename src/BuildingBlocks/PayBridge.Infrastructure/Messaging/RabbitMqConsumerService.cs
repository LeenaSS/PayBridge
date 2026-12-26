using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayBridge.BuildingBlocks.Observability;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace PayBridge.Infrastructure.Messaging;

public sealed record MessageContext(
    string MessageId,
    string RoutingKey,
    int RetryCount,
    bool IsRedelivered,
    IReadOnlyDictionary<string, object?> Headers);

/// <summary>Throw from a handler when retrying can never succeed (bad data); the message goes straight to the DLQ.</summary>
public sealed class NonRetryableMessageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Base class for RabbitMQ consumers with manual acknowledgements, tracing, metrics, delayed
/// exponential retries through a retry queue, dead-lettering, and pause/resume support.
/// </summary>
public abstract class RabbitMqConsumerService<TMessage> : BackgroundService where TMessage : class
{
    public const string RetryCountHeader = "x-retry-count";
    public const string LastErrorHeader = "x-last-error";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RabbitMqConnectionProvider _connections;
    private readonly RabbitMqOptions _options;
    protected readonly ILogger Logger;

    protected RabbitMqConsumerService(RabbitMqConnectionProvider connections, IOptions<RabbitMqOptions> options, ILogger logger)
    {
        _connections = connections;
        _options = options.Value;
        Logger = logger;
    }

    protected abstract string QueueName { get; }
    protected abstract IReadOnlyCollection<string> RoutingKeys { get; }
    protected virtual int MaxRetryAttempts => _options.MaxRetryAttempts;
    protected virtual TimeSpan PauseCheckInterval => TimeSpan.FromSeconds(2);

    protected abstract Task HandleMessageAsync(TMessage message, MessageContext context, CancellationToken ct);

    /// <summary>Return false to pause consumption (messages stay safely in the queue).</summary>
    protected virtual Task<bool> IsEnabledAsync(CancellationToken ct) => Task.FromResult(true);

    /// <summary>Hook invoked right before a message is dead-lettered (e.g. to fail the payment).</summary>
    protected virtual Task OnDeadLetterAsync(TMessage? message, MessageContext context, Exception error, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>Set once the queue topology is declared and consumption has started (used by tests and readiness).</summary>
    public bool IsConsuming { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunChannelAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                IsConsuming = false;
                Logger.LogWarning(ex, "Consumer for {Queue} lost its channel; reconnecting in 5s", QueueName);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { });
            }
        }
    }

    private async Task RunChannelAsync(CancellationToken stoppingToken)
    {
        var connection = await _connections.GetConnectionAsync(stoppingToken);
        // Publisher confirms on the consumer channel so a retry copy is durable before we ack the original.
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            stoppingToken);

        await RabbitMqTopology.DeclareConsumerQueueAsync(channel, QueueName, RoutingKeys, stoppingToken);
        await channel.BasicQosAsync(0, _options.PrefetchCount, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, ea) => OnMessageAsync(channel, ea, stoppingToken);

        string? consumerTag = null;
        while (!stoppingToken.IsCancellationRequested && channel.IsOpen)
        {
            var enabled = await SafeIsEnabledAsync(stoppingToken);
            if (enabled && consumerTag is null)
            {
                consumerTag = await channel.BasicConsumeAsync(QueueName, autoAck: false, consumer, stoppingToken);
                IsConsuming = true;
                Logger.LogInformation("Consuming from {Queue}", QueueName);
            }
            else if (!enabled && consumerTag is not null)
            {
                await channel.BasicCancelAsync(consumerTag, cancellationToken: stoppingToken);
                consumerTag = null;
                IsConsuming = false;
                Logger.LogWarning("Consumption from {Queue} paused by feature flag; messages stay queued", QueueName);
            }

            await Task.Delay(PauseCheckInterval, stoppingToken);
        }

        IsConsuming = false;
        if (!stoppingToken.IsCancellationRequested)
            throw new InvalidOperationException($"Channel for {QueueName} closed: {channel.CloseReason}");
    }

    private async Task<bool> SafeIsEnabledAsync(CancellationToken ct)
    {
        try { return await IsEnabledAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Could not evaluate consumer enablement for {Queue}; assuming enabled", QueueName);
            return true;
        }
    }

    private async Task OnMessageAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken stoppingToken)
    {
        var headers = ea.BasicProperties.Headers ?? new Dictionary<string, object?>();
        var parent = TraceContext.Extract(headers);
        var retryCount = ReadInt(headers, RetryCountHeader);
        var messageId = ea.BasicProperties.MessageId ?? Guid.NewGuid().ToString();
        var context = new MessageContext(messageId, ea.RoutingKey, retryCount, ea.Redelivered,
            headers.ToDictionary(k => k.Key, v => v.Value));

        using var activity = PayBridgeTelemetry.ActivitySource.StartActivity(
            $"{QueueName} process", ActivityKind.Consumer, parent.ActivityContext);
        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.operation.type", "process");
        activity?.SetTag("messaging.destination.name", QueueName);
        activity?.SetTag("messaging.rabbitmq.destination.routing_key", ea.RoutingKey);
        activity?.SetTag("messaging.message.id", messageId);
        activity?.SetTag("messaging.message.retry_count", retryCount);

        using var scope = Logger.BeginScope(new Dictionary<string, object>
        {
            ["MessageId"] = messageId,
            ["Queue"] = QueueName,
            ["RetryCount"] = retryCount
        });

        var started = Stopwatch.GetTimestamp();
        var outcome = "success";
        TMessage? message = null;
        try
        {
            try
            {
                message = JsonSerializer.Deserialize<TMessage>(ea.Body.Span, JsonOptions)
                          ?? throw new NonRetryableMessageException("Message body deserialized to null");
            }
            catch (JsonException ex)
            {
                throw new NonRetryableMessageException("Malformed message body", ex);
            }

            await HandleMessageAsync(message, context, stoppingToken);
            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: leave the message unacked so the broker redelivers it.
            outcome = "cancelled";
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);

            if (ex is NonRetryableMessageException || RetryBackoff.ShouldDeadLetter(retryCount, MaxRetryAttempts))
            {
                outcome = "dead_lettered";
                Logger.LogError(ex, "Message {MessageId} dead-lettered after {RetryCount} retries", messageId, retryCount);
                try { await OnDeadLetterAsync(message, context, ex, stoppingToken); }
                catch (Exception hookEx) { Logger.LogError(hookEx, "Dead-letter hook failed for {MessageId}", messageId); }

                await channel.BasicRejectAsync(ea.DeliveryTag, requeue: false, stoppingToken);
                PayBridgeTelemetry.MessagesDeadLettered.Add(1, new TagList { { "queue", QueueName } });
            }
            else
            {
                outcome = "retried";
                await ScheduleRetryAsync(channel, ea, retryCount + 1, ex, stoppingToken);
            }
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            var tags = new TagList { { "queue", QueueName }, { "outcome", outcome } };
            PayBridgeTelemetry.MessagesConsumed.Add(1, tags);
            PayBridgeTelemetry.MessageProcessingDuration.Record(elapsed, tags);
        }
    }

    private async Task ScheduleRetryAsync(IChannel channel, BasicDeliverEventArgs ea, int attempt, Exception error, CancellationToken ct)
    {
        var delay = RetryBackoff.Compute(attempt, TimeSpan.FromMilliseconds(_options.RetryBaseDelayMs),
            TimeSpan.FromMilliseconds(_options.RetryMaxDelayMs));

        var headers = new Dictionary<string, object?>(ea.BasicProperties.Headers ?? new Dictionary<string, object?>())
        {
            [RetryCountHeader] = attempt,
            [LastErrorHeader] = Truncate($"{error.GetType().Name}: {error.Message}", 500)
        };

        var props = new BasicProperties
        {
            MessageId = ea.BasicProperties.MessageId,
            Type = ea.BasicProperties.Type,
            ContentType = ea.BasicProperties.ContentType,
            DeliveryMode = DeliveryModes.Persistent,
            Expiration = ((long)delay.TotalMilliseconds).ToString(),
            Headers = headers
        };

        // Publish to the retry queue (confirmed) first, then ack the original => at-least-once.
        await channel.BasicPublishAsync("", RabbitMqTopology.RetryQueue(QueueName), mandatory: false, props, ea.Body, ct);
        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, ct);

        PayBridgeTelemetry.RetryAttempts.Add(1, new TagList { { "dependency", "rabbitmq" }, { "queue", QueueName } });
        Logger.LogWarning(error, "Handler failed; retry {Attempt}/{Max} scheduled in {DelayMs} ms",
            attempt, MaxRetryAttempts, delay.TotalMilliseconds);
    }

    private static int ReadInt(IDictionary<string, object?> headers, string key) =>
        headers.TryGetValue(key, out var value)
            ? value switch
            {
                int i => i,
                long l => (int)l,
                byte[] b when int.TryParse(Encoding.UTF8.GetString(b), out var parsed) => parsed,
                string s when int.TryParse(s, out var parsed) => parsed,
                _ => 0
            }
            : 0;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
